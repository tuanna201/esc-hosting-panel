using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record BackupSubscriptionOutcome(Guid SiteId, string Hostname, string Status, Guid? BackupId, Guid? OperationId);
public sealed record TenantBackupRow(Guid BackupId, Guid SiteId, string Hostname, string Scope, string Origin, string State, DateTime CreatedUtc, DateTime RetentionUntilUtc, ulong? TotalSizeBytes, string StorageProvider, bool HasFiles, bool HasDatabases, bool Busy, string? LastErrorCode);
public sealed record BackupRestoreOutcome(AccountStateResult Result, Guid OperationId, Guid? SafetyBackupId);

// Backup management slice (migration 057). Everything here is reached only when the API has
// ESC_PANEL_BACKUP_MANAGE=1. Nothing in this file touches the Agent protocol: a user delete only moves
// the retention date to "now" (the existing, separately gated retention cleanup removes the artifacts),
// and the pre-restore safety snapshot is an ordinary create operation that the restore waits for.
public sealed partial class MariaDbBackupStore
{
    public const int SafetySnapshotRetentionDays = 7;
    public const int SafetySnapshotsKeptPerSite = 2;

    // Delete = expire now. The backup cannot be restored or exported from this moment (both require an
    // unexpired retention date); the Agent's retention cleanup then deletes the generated set under the
    // fixed backup root, and the row stays as 'deleted' for the audit trail.
    public async Task<AccountStateResult> RequestDeleteAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid backupId, CancellationToken token = default)
    {
        if (backupId == Guid.Empty) throw new ArgumentException("Invalid backup.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var update = conn.CreateCommand(); update.Transaction = tx;
        update.CommandText = @"UPDATE hosting_backup_sets b SET b.retention_until_utc=UTC_TIMESTAMP(6)
WHERE b.backup_id=@backup AND b.site_id=@site AND b.state='ready' AND b.artifact_backup_id IS NULL AND b.retention_until_utc>UTC_TIMESTAMP(6)
AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE (o.backup_id=b.backup_id OR o.requires_backup_id=b.backup_id) AND o.state IN('queued','leased','needsAttention'))
AND NOT EXISTS(SELECT 1 FROM hosting_migrations m WHERE m.source_backup_id=b.backup_id AND m.state NOT IN ('rolledBack','cancelled'))";
        update.Parameters.AddWithValue("@backup", backupId.ToString("D")); update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1)
        {
            await using var exists = conn.CreateCommand(); exists.Transaction = tx;
            exists.CommandText = "SELECT state FROM hosting_backup_sets WHERE backup_id=@backup AND site_id=@site AND state<>'deleted'";
            exists.Parameters.AddWithValue("@backup", backupId.ToString("D")); exists.Parameters.AddWithValue("@site", siteId.ToString("D"));
            return await exists.ExecuteScalarAsync(token) is null ? AccountStateResult.NotFound : AccountStateResult.Conflict;
        }
        await AuditAsync(conn, tx, accountId, "backup.delete.requested", backupId.ToString("D"), Guid.NewGuid(), token);
        await tx.CommitAsync(token); return AccountStateResult.Success;
    }

    // Restore behind a pre-restore safety snapshot of the live site. The restore operation is queued with
    // requires_backup_id, which the claim query honours: the Agent cannot claim the restore until the
    // snapshot is 'ready'. If the snapshot fails the restore is cancelled and the live site is untouched.
    public async Task<BackupRestoreOutcome> RequestRestoreWithSafetyAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid backupId, CancellationToken token = default, string? components = null)
    {
        if (backupId == Guid.Empty || !ValidComponents(components)) throw new ArgumentException("Invalid restore request.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return new(auth.Result, Guid.Empty, null);
        await using (var backup = conn.CreateCommand())
        {
            backup.Transaction = tx;
            backup.CommandText = @"SELECT backup_id FROM hosting_backup_sets
WHERE backup_id=@backup AND site_id=@site AND state='ready' AND retention_until_utc>UTC_TIMESTAMP(6) AND manifest_sha256 IS NOT NULL FOR UPDATE";
            backup.Parameters.AddWithValue("@backup", backupId.ToString("D")); backup.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (await backup.ExecuteScalarAsync(token) is null) return new(AccountStateResult.NotFound, Guid.Empty, null);
        }
        bool hasFiles = false, hasDatabases = false;
        await using (var kinds = conn.CreateCommand())
        {
            kinds.Transaction = tx;
            kinds.CommandText = @"SELECT item_kind,SUM(state<>'succeeded' OR sha256 IS NULL OR storage_key IS NULL OR size_bytes IS NULL) FROM hosting_backup_items WHERE backup_id=@backup GROUP BY item_kind";
            kinds.Parameters.AddWithValue("@backup", backupId.ToString("D"));
            await using var r = await kinds.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
            {
                if (Convert.ToInt64(r.GetValue(1)) != 0) return new(AccountStateResult.Conflict, Guid.Empty, null);
                if (r.GetString(0) == "files") hasFiles = true; else hasDatabases = true;
            }
        }
        if (!hasFiles && !hasDatabases) return new(AccountStateResult.Conflict, Guid.Empty, null);
        // Partial restore: only the chosen component is replaced, so only that component is snapshotted.
        if (components == "files") { if (!hasFiles) return new(AccountStateResult.Conflict, Guid.Empty, null); hasDatabases = false; }
        if (components == "databases") { if (!hasDatabases) return new(AccountStateResult.Conflict, Guid.Empty, null); hasFiles = false; }

        // The snapshot is quota-aware (measured disk/bandwidth and plan retention) but is not counted against
        // MaxBackupSetsPerSite: otherwise a customer at the set limit could never restore.
        var quota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (quota is not null && (SafetySnapshotRetentionDays > quota.BackupRetentionDays || !await MariaDbHostingQuota.WithinMeasuredResourceLimitsAsync(conn, tx, quota, token)))
            return new(AccountStateResult.Conflict, Guid.Empty, null);
        await using (var active = conn.CreateCommand())
        {
            active.Transaction = tx;
            active.CommandText = "SELECT COUNT(*) FROM hosting_backup_operations WHERE site_id=@site AND operation_kind='create' AND state IN('queued','leased')";
            active.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await active.ExecuteScalarAsync(token)) != 0) return new(AccountStateResult.Conflict, Guid.Empty, null);
        }

        var databases = new List<(Guid Id, string Engine)>();
        if (hasDatabases)
        {
            await using var db = conn.CreateCommand(); db.Transaction = tx;
            db.CommandText = "SELECT database_id,engine FROM website_databases WHERE site_id=@site AND state='ready' ORDER BY database_id";
            db.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var r = await db.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) databases.Add((Guid.Parse(r.GetString(0)), r.GetString(1)));
        }
        var snapshotFiles = hasFiles;
        var snapshotDatabases = hasDatabases && databases.Count > 0;
        // Databases-only backup but the site has no database left to snapshot: nothing to protect, nothing to restore into.
        if (!snapshotFiles && !snapshotDatabases) return new(AccountStateResult.Conflict, Guid.Empty, null);
        var scope = snapshotFiles && snapshotDatabases ? "full" : snapshotFiles ? "files" : "databases";

        // Keep at most SafetySnapshotsKeptPerSite snapshots: expire the oldest idle ones (cleanup deletes them).
        var surplus = new List<Guid>();
        await using (var old = conn.CreateCommand())
        {
            old.Transaction = tx;
            old.CommandText = @"SELECT b.backup_id FROM hosting_backup_sets b WHERE b.site_id=@site AND b.origin='pre-restore' AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6)
AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE (o.backup_id=b.backup_id OR o.requires_backup_id=b.backup_id) AND o.state IN('queued','leased','needsAttention'))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 100 OFFSET @keep";
            old.Parameters.AddWithValue("@site", siteId.ToString("D")); old.Parameters.AddWithValue("@keep", SafetySnapshotsKeptPerSite - 1);
            await using var r = await old.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) surplus.Add(Guid.Parse(r.GetString(0)));
        }
        foreach (var id in surplus)
        {
            await using var expire = conn.CreateCommand(); expire.Transaction = tx;
            expire.CommandText = "UPDATE hosting_backup_sets SET retention_until_utc=UTC_TIMESTAMP(6) WHERE backup_id=@backup AND origin='pre-restore' AND state='ready'";
            expire.Parameters.AddWithValue("@backup", id.ToString("D")); await expire.ExecuteNonQueryAsync(token);
        }

        var storage = await ReadStorageAsync(conn, tx, auth.ServerId!, token);
        var safetyId = Guid.NewGuid(); var safetyOp = Guid.NewGuid(); var restoreOp = Guid.NewGuid();
        await using (var set = conn.CreateCommand())
        {
            set.Transaction = tx;
            set.CommandText = @"INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,origin,storage_provider,storage_endpoint,storage_region,storage_bucket,storage_prefix,state,created_utc,retention_until_utc)
VALUES(@backup,@site,@actor,@scope,'pre-restore',@provider,@endpoint,@region,@bucket,@prefix,'queued',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @days DAY))";
            set.Parameters.AddWithValue("@backup", safetyId.ToString("D")); set.Parameters.AddWithValue("@site", siteId.ToString("D")); set.Parameters.AddWithValue("@actor", accountId.ToString("D")); set.Parameters.AddWithValue("@scope", scope);
            set.Parameters.AddWithValue("@provider", storage.Provider); set.Parameters.AddWithValue("@endpoint", (object?)storage.Endpoint ?? DBNull.Value); set.Parameters.AddWithValue("@region", (object?)storage.Region ?? DBNull.Value); set.Parameters.AddWithValue("@bucket", (object?)storage.Bucket ?? DBNull.Value); set.Parameters.AddWithValue("@prefix", storage.Prefix);
            set.Parameters.AddWithValue("@days", SafetySnapshotRetentionDays); await set.ExecuteNonQueryAsync(token);
        }
        if (snapshotFiles)
        {
            await using var item = conn.CreateCommand(); item.Transaction = tx;
            item.CommandText = "INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state) VALUES(@item,@backup,'files','queued')";
            item.Parameters.AddWithValue("@item", Guid.NewGuid().ToString("D")); item.Parameters.AddWithValue("@backup", safetyId.ToString("D")); await item.ExecuteNonQueryAsync(token);
        }
        if (snapshotDatabases)
            foreach (var d in databases)
            {
                await using var item = conn.CreateCommand(); item.Transaction = tx;
                item.CommandText = "INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,database_id,engine,state) VALUES(@item,@backup,'database',@db,@engine,'queued')";
                item.Parameters.AddWithValue("@item", Guid.NewGuid().ToString("D")); item.Parameters.AddWithValue("@backup", safetyId.ToString("D")); item.Parameters.AddWithValue("@db", d.Id.ToString("D")); item.Parameters.AddWithValue("@engine", d.Engine); await item.ExecuteNonQueryAsync(token);
            }
        await InsertOperationAsync(conn, tx, safetyOp, safetyId, siteId, accountId, "create", null, token);
        try { await InsertOperationAsync(conn, tx, restoreOp, backupId, siteId, accountId, "restore", safetyId, token, components); }
        catch (MySqlException ex) when (ex.Number == 1062) { return new(AccountStateResult.Conflict, Guid.Empty, null); }
        await AuditAsync(conn, tx, accountId, "backup.restore.requested", backupId.ToString("D"), restoreOp, token);
        await AuditAsync(conn, tx, accountId, "backup.safety.requested", safetyId.ToString("D"), safetyOp, token);
        await tx.CommitAsync(token);
        return new(AccountStateResult.Success, restoreOp, safetyId);
    }

    private static async Task InsertOperationAsync(MySqlConnection conn, MySqlTransaction tx, Guid operationId, Guid backupId, Guid siteId, Guid actor, string kind, Guid? requires, CancellationToken token, string? components = null)
    {
        await using var op = conn.CreateCommand(); op.Transaction = tx;
        op.CommandText = "INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,requires_backup_id,restore_components,operation_kind,state,created_utc) VALUES(@op,@backup,@site,@actor,@requires,@components,@kind,'queued',UTC_TIMESTAMP(6))";
        op.Parameters.AddWithValue("@op", operationId.ToString("D")); op.Parameters.AddWithValue("@backup", backupId.ToString("D")); op.Parameters.AddWithValue("@site", siteId.ToString("D")); op.Parameters.AddWithValue("@actor", actor.ToString("D"));
        op.Parameters.AddWithValue("@requires", requires is null ? DBNull.Value : requires.Value.ToString("D")); op.Parameters.AddWithValue("@kind", kind); op.Parameters.AddWithValue("@components", (object?)components ?? DBNull.Value);
        await op.ExecuteNonQueryAsync(token);
    }

    // A restore waiting for a safety snapshot is cancelled (never run) when the snapshot did not become ready.
    private static async Task CancelRestoresWaitingForAsync(MySqlConnection conn, MySqlTransaction tx, Guid snapshotBackupId, CancellationToken token)
    {
        await using var cancel = conn.CreateCommand(); cancel.Transaction = tx;
        cancel.CommandText = "UPDATE hosting_backup_operations SET state='cancelled',error_code='safety-snapshot-failed',finished_utc=UTC_TIMESTAMP(6) WHERE requires_backup_id=@backup AND state='queued'";
        cancel.Parameters.AddWithValue("@backup", snapshotBackupId.ToString("D")); await cancel.ExecuteNonQueryAsync(token);
    }

    // Restores whose snapshot was lost or never started within six hours are cancelled instead of waiting forever.
    private static async Task CancelStalledRestoresAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken token)
    {
        await using var cancel = conn.CreateCommand(); cancel.Transaction = tx;
        cancel.CommandText = @"UPDATE hosting_backup_operations r JOIN hosting_backup_sets s ON s.backup_id=r.requires_backup_id
SET r.state='cancelled',r.error_code='safety-snapshot-unavailable',r.finished_utc=UTC_TIMESTAMP(6)
WHERE r.operation_kind='restore' AND r.state='queued' AND (s.state IN('needsAttention','deleting','deleted') OR r.created_utc<DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 6 HOUR))";
        await cancel.ExecuteNonQueryAsync(token);
    }

    // One backup per active website of a subscription. Each website is authorised, quota-checked and queued
    // on its own, so a quota or conflict on one website never blocks the others.
    public async Task<IReadOnlyList<BackupSubscriptionOutcome>?> RequestSubscriptionBackupAsync(Guid accountId, Guid sessionId, string tenantId, Guid subscriptionId, string? scope, int retentionDays, CancellationToken token = default)
    {
        if (scope is not ("files" or "databases" or "full") || retentionDays is < 1 or > 90 || subscriptionId == Guid.Empty) throw new ArgumentException("Invalid backup request.");
        var sites = new List<(Guid SiteId, string Hostname)>();
        await using (var conn = MariaDbConnections.Create(connectionString))
        {
            await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
            if (!await AuthorizeTenantAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
            await using var list = conn.CreateCommand(); list.Transaction = tx;
            list.CommandText = "SELECT site_id,"+"COALESCE((SELECT d.hostname FROM hosting_domains d WHERE d.site_id=w.site_id AND d.domain_kind='primary' LIMIT 1),w.site_name)"+" FROM hosting_websites w WHERE tenant_id=@tenant AND subscription_id=@sub AND deprovisioned_utc IS NULL ORDER BY site_name LIMIT 50";
            list.Parameters.AddWithValue("@tenant", tenantId); list.Parameters.AddWithValue("@sub", subscriptionId.ToString("D"));
            await using var r = await list.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) sites.Add((Guid.Parse(r.GetString(0)), r.GetString(1)));
            await r.DisposeAsync(); await tx.CommitAsync(token);
        }
        var outcomes = new List<BackupSubscriptionOutcome>();
        foreach (var site in sites)
        {
            try
            {
                var created = await RequestCreateAsync(accountId, sessionId, tenantId, site.SiteId, scope, retentionDays, token);
                outcomes.Add(new(site.SiteId, site.Hostname, created.Result switch
                {
                    AccountStateResult.Success => "queued",
                    AccountStateResult.Conflict => "conflict",
                    AccountStateResult.NotFound => "notReady",
                    _ => "forbidden"
                }, created.Result == AccountStateResult.Success ? created.BackupId : null, created.Result == AccountStateResult.Success ? created.OperationId : null));
            }
            catch (SubscriptionUnavailableException) { outcomes.Add(new(site.SiteId, site.Hostname, "subscriptionUnavailable", null, null)); }
        }
        return outcomes;
    }

    // One list for the whole tenant (Plesk's Backup Manager shows every backup together): read-only, newest first.
    // HasFiles/HasDatabases say which components a partial restore may choose; Busy is true while an operation is in flight.
    public async Task<IReadOnlyList<TenantBackupRow>?> ListTenantAsync(Guid accountId, Guid sessionId, string tenantId, Guid? siteId, int limit, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeTenantAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = @"SELECT b.backup_id,b.site_id,COALESCE((SELECT d.hostname FROM hosting_domains d WHERE d.site_id=w.site_id AND d.domain_kind='primary' LIMIT 1),w.site_name),
 b.scope_kind,b.origin,b.state,b.created_utc,b.retention_until_utc,b.total_size_bytes,b.storage_provider,
 EXISTS(SELECT 1 FROM hosting_backup_items i WHERE i.backup_id=b.backup_id AND i.item_kind='files' AND i.state='succeeded'),
 EXISTS(SELECT 1 FROM hosting_backup_items i WHERE i.backup_id=b.backup_id AND i.item_kind='database' AND i.state='succeeded'),
 EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE (o.backup_id=b.backup_id OR o.requires_backup_id=b.backup_id) AND o.state IN('queued','leased','needsAttention')),
 (SELECT o.error_code FROM hosting_backup_operations o WHERE o.backup_id=b.backup_id ORDER BY o.created_utc DESC,o.operation_id DESC LIMIT 1)
FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id
WHERE w.tenant_id=@tenant AND b.state<>'deleted' AND (@site IS NULL OR b.site_id=@site)
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT @limit";
        cmd.Parameters.AddWithValue("@tenant", tenantId); cmd.Parameters.AddWithValue("@site", siteId is null ? DBNull.Value : siteId.Value.ToString("D")); cmd.Parameters.AddWithValue("@limit", limit);
        var rows = new List<TenantBackupRow>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token))
                rows.Add(new(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc), DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc), r.IsDBNull(8) ? null : r.GetUInt64(8), r.GetString(9),
                    Convert.ToInt64(r.GetValue(10)) != 0, Convert.ToInt64(r.GetValue(11)) != 0, Convert.ToInt64(r.GetValue(12)) != 0, r.IsDBNull(13) ? null : r.GetString(13)));
        await tx.CommitAsync(token); return rows;
    }

    private static async Task<bool> AuthorizeTenantAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, string tenantId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128) return false;
        await using var account = conn.CreateCommand(); account.Transaction = tx;
        account.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@a AND enabled=1 FOR UPDATE"; account.Parameters.AddWithValue("@a", accountId.ToString("D"));
        var role = await account.ExecuteScalarAsync(token) as string; if (role is not ("Admin" or "Reseller" or "Customer")) return false;
        await using var session = conn.CreateCommand(); session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@a", accountId.ToString("D")); session.Parameters.AddWithValue("@s", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return false;
        if (role == "Admin") return true;
        await using var member = conn.CreateCommand(); member.Transaction = tx;
        member.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@a AND tenant_id=@t FOR UPDATE"; member.Parameters.AddWithValue("@a", accountId.ToString("D")); member.Parameters.AddWithValue("@t", tenantId);
        return await member.ExecuteScalarAsync(token) is not null;
    }
}
