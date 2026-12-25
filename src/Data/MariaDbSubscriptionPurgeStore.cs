using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record PurgeDatabaseLease(Guid DatabaseId, string Engine, string DatabaseName, string LoginName);
public sealed record PurgeTransferLease(Guid AccessId, string Protocol, string LoginName);
public sealed record PurgeBackupLease(Guid BackupId, bool OwnsArtifacts, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix);
public sealed record PurgeCertificateLease(Guid OrderId, string Hostname, string CertificateSha256, bool SharedElsewhere);
public sealed record SubscriptionPurgeLease(Guid OperationId, Guid LeaseToken, Guid RemovalId, Guid SiteId, Guid SubscriptionId, int StorageLayoutVersion,
    IReadOnlyList<string> Hostnames, IReadOnlyList<PurgeDatabaseLease> Databases, IReadOnlyList<PurgeTransferLease> Transfer,
    IReadOnlyList<PurgeBackupLease> Backups, IReadOnlyList<PurgeCertificateLease> Certificates, bool LastSiteOfSubscription, DateTime ExpiresUtc);

/// <summary>
/// Leases one website data-deletion operation to the Agent of the server that hosts the website, and records the result.
/// A lease only exists for a website that (a) belongs to the removal's own subscription, (b) lives on the claiming
/// server, (c) is already deprovisioned from IIS, and (d) has no other operation in flight. The lease lists the exact
/// resources recorded for that website; the Agent can delete nothing else.
/// </summary>
public sealed class MariaDbSubscriptionPurgeStore(string connectionString)
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(60);
    private const int MaxReportItems = 2000;

    public async Task<SubscriptionPurgeLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;

        string operationId, removalId, siteId, subscriptionId; int layout;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT p.operation_id,p.removal_id,p.site_id,p.subscription_id,w.storage_layout_version
FROM subscription_purge_operations p
JOIN subscription_removals r ON r.removal_id=p.removal_id AND r.subscription_id=p.subscription_id AND r.state='running'
JOIN subscription_removal_steps st ON st.removal_id=p.removal_id AND st.step_no=p.step_no AND st.site_id=p.site_id AND st.step_kind='purgeData' AND st.state='queued' AND st.operation_id=p.operation_id
JOIN hosting_websites w ON w.site_id=p.site_id AND w.subscription_id=p.subscription_id AND w.server_id=@server AND w.deprovisioned_utc IS NOT NULL
WHERE p.state='queued'
 AND NOT EXISTS(SELECT 1 FROM website_operations o WHERE o.site_id=w.site_id AND o.state IN('queued','leased','needsAttention'))
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE o.site_id=w.site_id AND o.state IN('queued','leased','needsAttention'))
 AND NOT EXISTS(SELECT 1 FROM website_file_operations o WHERE o.site_id=w.site_id AND o.state IN('queued','leased'))
 AND NOT EXISTS(SELECT 1 FROM database_operations o JOIN website_databases d ON d.database_id=o.database_id WHERE d.site_id=w.site_id AND o.state IN('queued','leased','needsAttention'))
ORDER BY p.created_utc,p.operation_id LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            operationId = reader.GetString(0); removalId = reader.GetString(1); siteId = reader.GetString(2); subscriptionId = reader.GetString(3); layout = reader.GetByte(4);
        }

        var hostnames = await ReadAsync(conn, tx, "SELECT hostname FROM hosting_domains WHERE site_id=@site ORDER BY hostname", siteId, null, r => r.GetString(0), token);
        var databases = await ReadAsync(conn, tx, "SELECT database_id,engine,database_name,login_name FROM website_databases WHERE site_id=@site AND server_id=@server AND state<>'deleted' ORDER BY database_id", siteId, identity.ServerId,
            r => new PurgeDatabaseLease(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3)), token);
        var transfer = await ReadAsync(conn, tx, "SELECT access_id,protocol,login_name FROM website_transfer_access WHERE site_id=@site ORDER BY protocol", siteId, null,
            r => new PurgeTransferLease(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2)), token);
        var backups = await ReadAsync(conn, tx, @"SELECT b.backup_id,b.artifact_backup_id IS NULL,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix
FROM hosting_backup_sets b WHERE b.site_id=@site AND b.state<>'deleted' ORDER BY b.created_utc,b.backup_id", siteId, null,
            r => new PurgeBackupLease(Guid.Parse(r.GetString(0)), r.GetBoolean(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6)), token);
        var certificates = await ReadAsync(conn, tx, @"SELECT o.order_id,o.hostname,o.certificate_sha256,
 EXISTS(SELECT 1 FROM website_ssl_orders x JOIN hosting_websites xw ON xw.site_id=x.site_id
        WHERE x.certificate_sha256=o.certificate_sha256 AND x.state<>'deleted' AND xw.site_id<>o.site_id AND (xw.subscription_id IS NULL OR xw.subscription_id<>@subscription))
FROM website_ssl_orders o WHERE o.site_id=@site AND o.certificate_sha256 IS NOT NULL AND o.state<>'deleted' ORDER BY o.created_utc,o.order_id", siteId, null,
            r => new PurgeCertificateLease(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetBoolean(3)), token, subscriptionId);

        // A migration clone borrows another set's artifacts. Never delete a set that something outside this subscription still borrows from.
        await using (var borrowed = conn.CreateCommand())
        {
            borrowed.Transaction = tx;
            borrowed.CommandText = @"SELECT COUNT(*) FROM hosting_backup_sets child JOIN hosting_backup_sets parent ON parent.backup_id=child.artifact_backup_id
JOIN hosting_websites cw ON cw.site_id=child.site_id
WHERE parent.site_id=@site AND child.state<>'deleted' AND (cw.subscription_id IS NULL OR cw.subscription_id<>@subscription)";
            borrowed.Parameters.AddWithValue("@site", siteId); borrowed.Parameters.AddWithValue("@subscription", subscriptionId);
            if (Convert.ToInt64(await borrowed.ExecuteScalarAsync(token)) != 0)
            {
                await FinishOperationAsync(conn, tx, operationId, "needsAttention", "backup_borrowed_elsewhere", null, token);
                await AuditAsync(conn, tx, "hosting.subscription.purge.refused", siteId, "failure", removalId, token);
                await tx.CommitAsync(token);
                return null;
            }
        }

        bool last;
        await using (var others = conn.CreateCommand())
        {
            others.Transaction = tx;
            others.CommandText = "SELECT COUNT(*) FROM subscription_removal_steps WHERE removal_id=@r AND step_kind='purgeData' AND state<>'done' AND site_id<>@site";
            others.Parameters.AddWithValue("@r", removalId); others.Parameters.AddWithValue("@site", siteId);
            last = Convert.ToInt64(await others.ExecuteScalarAsync(token)) == 0;
        }

        var lease = Guid.NewGuid();
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE subscription_purge_operations SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @minutes MINUTE) WHERE operation_id=@id AND state='queued'";
            update.Parameters.AddWithValue("@lease", lease.ToString("D")); update.Parameters.AddWithValue("@minutes", (int)LeaseDuration.TotalMinutes); update.Parameters.AddWithValue("@id", operationId);
            if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        }
        DateTime expires;
        await using (var expiry = conn.CreateCommand())
        {
            expiry.Transaction = tx; expiry.CommandText = "SELECT lease_until_utc FROM subscription_purge_operations WHERE operation_id=@id"; expiry.Parameters.AddWithValue("@id", operationId);
            expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token))!, DateTimeKind.Utc);
        }
        await AuditAsync(conn, tx, "hosting.subscription.purge.claimed", siteId, "success", removalId, token);
        await tx.CommitAsync(token);
        return new(Guid.Parse(operationId), lease, Guid.Parse(removalId), Guid.Parse(siteId), Guid.Parse(subscriptionId), layout, hostnames, databases, transfer, backups, certificates, last, expires);
    }

    /// <summary>
    /// Records the Agent's report. The panel only marks a resource deleted when the Agent says it is gone AND the resource
    /// row belongs to the operation's own website; afterwards it re-checks that nothing recorded for the website remains.
    /// </summary>
    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, bool success, IReadOnlyList<PurgeItemReport>? items, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty || items is null || items.Count > MaxReportItems) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;

        string siteId, removalId;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT p.site_id,p.removal_id FROM subscription_purge_operations p JOIN hosting_websites w ON w.site_id=p.site_id AND w.server_id=@server
WHERE p.operation_id=@id AND p.state='leased' AND p.lease_token=@lease AND p.lease_until_utc>UTC_TIMESTAMP(6) FOR UPDATE";
            select.Parameters.AddWithValue("@server", identity.ServerId); select.Parameters.AddWithValue("@id", operationId.ToString("D")); select.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            siteId = reader.GetString(0); removalId = reader.GetString(1);
        }

        var clean = items.Where(i => i is { Kind.Length: > 0 and <= 16, Id.Length: > 0 and <= 64, Outcome.Length: > 0 and <= 16 }).ToArray();
        var allGone = clean.Length == items.Count && clean.Length > 0 && clean.All(i => i.IsGone || i.Outcome == PurgeItemReport.Skipped);
        foreach (var item in clean)
        {
            if (item.IsGone || item.Outcome == PurgeItemReport.Skipped) await MarkGoneAsync(conn, tx, item, siteId, token);
            await AuditAsync(conn, tx, "hosting.subscription.purge." + new string(item.Kind.Where(char.IsAsciiLetter).ToArray()), item.Id, item.IsGone || item.Outcome == PurgeItemReport.Skipped ? "success" : "failure", removalId, token);
        }
        var filesGone = clean.Any(i => i.Kind == "files" && i.IsGone);
        var remaining = filesGone ? await RemainingAsync(conn, tx, siteId, identity.ServerId, token) : -1;
        var ok = success && allGone && filesGone && remaining == 0;
        if (ok)
        {
            await using var retention = conn.CreateCommand();
            retention.Transaction = tx;
            retention.CommandText = "UPDATE website_retention SET state='purged',updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site";
            retention.Parameters.AddWithValue("@site", siteId);
            await retention.ExecuteNonQueryAsync(token);
        }
        var firstProblem = clean.FirstOrDefault(i => !(i.IsGone || i.Outcome == PurgeItemReport.Skipped));
        var error = ok ? null : firstProblem is not null ? Truncate(firstProblem.Kind + ":" + (firstProblem.Code ?? firstProblem.Outcome), 80) : !filesGone ? "files_not_deleted" : remaining != 0 ? "consistency_remaining" : "agent_reported_failure";
        var json = JsonSerializer.Serialize(clean.Select(i => new { i.Kind, i.Id, i.Outcome, i.Code }));
        await FinishOperationAsync(conn, tx, operationId.ToString("D"), ok ? "succeeded" : "needsAttention", error, json.Length > 60000 ? json[..60000] : json, token);
        await AuditAsync(conn, tx, ok ? "hosting.subscription.purge.completed" : "hosting.subscription.purge.needs_attention", siteId, ok ? "success" : "failure", removalId, token);
        await tx.CommitAsync(token);
        return true;
    }

    /// <summary>Counts recorded resources of the website that are not yet marked deleted (databases on this server, logins, backups).</summary>
    internal static async Task<long> RemainingAsync(MySqlConnection conn, MySqlTransaction tx, string siteId, string serverId, CancellationToken token)
    {
        await using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = @"SELECT (SELECT COUNT(*) FROM website_databases WHERE site_id=@site AND state<>'deleted')
 +(SELECT COUNT(*) FROM website_transfer_access WHERE site_id=@site)
 +(SELECT COUNT(*) FROM hosting_backup_sets WHERE site_id=@site AND state<>'deleted')
 +(SELECT COUNT(*) FROM website_ssl_orders WHERE site_id=@site AND certificate_sha256 IS NOT NULL AND state<>'deleted')";
        c.Parameters.AddWithValue("@site", siteId);
        return Convert.ToInt64(await c.ExecuteScalarAsync(token));
    }

    private static async Task MarkGoneAsync(MySqlConnection conn, MySqlTransaction tx, PurgeItemReport item, string siteId, CancellationToken token)
    {
        string? sql = item.Kind switch
        {
            "database" => "UPDATE website_databases SET state='deleted',updated_utc=UTC_TIMESTAMP(6) WHERE database_id=@id AND site_id=@site",
            "transfer" => "DELETE FROM website_transfer_access WHERE access_id=@id AND site_id=@site",
            "backup" => "UPDATE hosting_backup_sets SET state='deleted' WHERE backup_id=@id AND site_id=@site",
            "certificate" => "UPDATE website_ssl_orders SET state='deleted',updated_utc=UTC_TIMESTAMP(6) WHERE order_id=@id AND site_id=@site",
            _ => null
        };
        if (sql is null || !Guid.TryParse(item.Id, out var id)) return;
        await using var c = conn.CreateCommand();
        c.Transaction = tx; c.CommandText = sql;
        c.Parameters.AddWithValue("@id", id.ToString("D")); c.Parameters.AddWithValue("@site", siteId);
        await c.ExecuteNonQueryAsync(token);
    }

    private static async Task FinishOperationAsync(MySqlConnection conn, MySqlTransaction tx, string operationId, string state, string? error, string? json, CancellationToken token)
    {
        await using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "UPDATE subscription_purge_operations SET state=@s,lease_token=NULL,lease_until_utc=NULL,finished_utc=UTC_TIMESTAMP(6),error_code=@e,report_json=@j WHERE operation_id=@id";
        c.Parameters.AddWithValue("@s", state); c.Parameters.AddWithValue("@e", (object?)error ?? DBNull.Value); c.Parameters.AddWithValue("@j", (object?)json ?? DBNull.Value); c.Parameters.AddWithValue("@id", operationId);
        await c.ExecuteNonQueryAsync(token);
    }

    private static async Task<List<T>> ReadAsync<T>(MySqlConnection conn, MySqlTransaction tx, string sql, string siteId, string? serverId, Func<MySqlDataReader, T> map, CancellationToken token, string? subscriptionId = null)
    {
        var list = new List<T>();
        await using var c = conn.CreateCommand();
        c.Transaction = tx; c.CommandText = sql;
        c.Parameters.AddWithValue("@site", siteId);
        if (sql.Contains("@server")) c.Parameters.AddWithValue("@server", serverId);
        if (sql.Contains("@subscription")) c.Parameters.AddWithValue("@subscription", subscriptionId);
        await using var r = await c.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) list.Add(map(r));
        return list;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, string action, string target, string outcome, string correlation, CancellationToken token)
    {
        await using var a = conn.CreateCommand();
        a.Transaction = tx;
        a.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),'system',@action,@target,@outcome,@c)";
        a.Parameters.AddWithValue("@e", Guid.NewGuid().ToString("D")); a.Parameters.AddWithValue("@action", action); a.Parameters.AddWithValue("@target", target); a.Parameters.AddWithValue("@outcome", outcome); a.Parameters.AddWithValue("@c", correlation);
        await a.ExecuteNonQueryAsync(token);
    }
}
