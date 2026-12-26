using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record BackupStateTotal(string State, long Count, ulong SizeBytes);
public sealed record BackupServerTotal(string ServerId, long Count, ulong SizeBytes);
public sealed record BackupOverviewRow(Guid BackupId, Guid SiteId, string TenantId, string SiteName, string Hostname, string ServerId, string Scope, string Origin, string State, DateTime CreatedUtc, DateTime RetentionUntilUtc, ulong? TotalSizeBytes, string StorageProvider);
public sealed record BackupOverview(
    long Websites, long WebsitesWithRecentReady, long WebsitesWithSchedule, long FailedLast24Hours,
    IReadOnlyList<BackupStateTotal> ByState, IReadOnlyList<BackupServerTotal> ByServer, IReadOnlyList<BackupOverviewRow> Recent);
public sealed record BackupGlobalSchedule(string Scope, string Cadence, int? DayOfWeek, string TimeUtc, int RetentionDays, bool Enabled, long InheritedWebsites, DateTime? UpdatedUtc);

// Admin overview and the global (default) backup schedule. Reads are plain SELECTs. The global schedule only ever
// writes rows into website_backup_schedules (flagged inherited=1) - the existing Agent-polled scheduler does the rest.
public sealed partial class MariaDbBackupAutomationStore
{
    public async Task<BackupOverview?> GetOverviewAsync(Guid accountId, Guid sessionId, string? tenantId, string? state, int limit, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        if (tenantId is not null && !ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        if (state is not null && state is not ("queued" or "running" or "ready" or "needsAttention" or "deleting")) throw new ArgumentException("Invalid state.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, accountId, sessionId, token)) return null;

        async Task<long> Count(string sql)
        {
            await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
            return Convert.ToInt64(await c.ExecuteScalarAsync(token));
        }
        var websites = await Count("SELECT COUNT(*) FROM hosting_websites WHERE deprovisioned_utc IS NULL");
        var recentReady = await Count(@"SELECT COUNT(DISTINCT b.site_id) FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id AND w.deprovisioned_utc IS NULL
WHERE b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6) AND b.created_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 7 DAY)");
        var scheduled = await Count("SELECT COUNT(*) FROM website_backup_schedules s JOIN hosting_websites w ON w.site_id=s.site_id AND w.deprovisioned_utc IS NULL WHERE s.enabled=1");
        var failed = await Count("SELECT COUNT(*) FROM hosting_backup_sets WHERE state='needsAttention' AND created_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 24 HOUR)");

        var byState = new List<BackupStateTotal>();
        await using (var c = conn.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "SELECT state,COUNT(*),COALESCE(SUM(total_size_bytes),0) FROM hosting_backup_sets WHERE state<>'deleted' GROUP BY state ORDER BY state";
            await using var r = await c.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) byState.Add(new(r.GetString(0), r.GetInt64(1), Convert.ToUInt64(r.GetValue(2))));
        }
        var byServer = new List<BackupServerTotal>();
        await using (var c = conn.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = @"SELECT w.server_id,COUNT(*),COALESCE(SUM(b.total_size_bytes),0) FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id
WHERE b.state IN('ready','deleting') GROUP BY w.server_id ORDER BY w.server_id LIMIT 100";
            await using var r = await c.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) byServer.Add(new(r.GetString(0), r.GetInt64(1), Convert.ToUInt64(r.GetValue(2))));
        }
        var recent = new List<BackupOverviewRow>();
        await using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = @"SELECT b.backup_id,b.site_id,w.tenant_id,w.site_name,COALESCE((SELECT d.hostname FROM hosting_domains d WHERE d.site_id=w.site_id AND d.domain_kind='primary' LIMIT 1),w.site_name),w.server_id,b.scope_kind,b.origin,b.state,b.created_utc,b.retention_until_utc,b.total_size_bytes,b.storage_provider
FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id
WHERE b.state<>'deleted' AND (@tenant IS NULL OR w.tenant_id=@tenant) AND (@state IS NULL OR b.state=@state)
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT @limit";
            c.Parameters.AddWithValue("@tenant", (object?)tenantId ?? DBNull.Value); c.Parameters.AddWithValue("@state", (object?)state ?? DBNull.Value); c.Parameters.AddWithValue("@limit", limit);
            await using var r = await c.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
                recent.Add(new(Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
                    DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc), DateTime.SpecifyKind(r.GetDateTime(10), DateTimeKind.Utc), r.IsDBNull(11) ? null : r.GetUInt64(11), r.GetString(12)));
        }
        await tx.CommitAsync(token);
        return new(websites, recentReady, scheduled, failed, byState, byServer, recent);
    }

    public async Task<BackupGlobalSchedule?> GetGlobalScheduleAsync(Guid accountId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, accountId, sessionId, token)) return null;
        long inherited;
        await using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM website_backup_schedules WHERE inherited=1"; inherited = Convert.ToInt64(await c.ExecuteScalarAsync(token)); }
        await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT scope_kind,cadence_kind,day_of_week,time_utc,retention_days,enabled,updated_utc FROM backup_global_schedule WHERE schedule_id=1";
        await using var r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) { await r.DisposeAsync(); await tx.CommitAsync(token); return new("full", "daily", null, "02:00", 7, false, inherited, null); }
        var result = new BackupGlobalSchedule(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetByte(2), TimeOnly.FromTimeSpan(r.GetTimeSpan(3)).ToString("HH:mm"), r.GetUInt16(4), r.GetBoolean(5), inherited, DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc));
        await r.DisposeAsync(); await tx.CommitAsync(token); return result;
    }

    // Saves the default and applies it. Websites with their own schedule (inherited=0, including a customer who
    // switched theirs off) are never touched; only websites without one, or already inheriting, follow the default.
    public async Task<AccountStateResult> SetGlobalScheduleAsync(Guid accountId, Guid sessionId, string? scope, string? cadence, int? dayOfWeek, string? timeUtc, int retentionDays, bool enabled, CancellationToken token = default)
    {
        if (scope is not ("files" or "databases" or "full") || cadence is not ("daily" or "weekly") || retentionDays is < 1 or > 90 || !TimeOnly.TryParseExact(timeUtc, "HH:mm", out var time)) throw new ArgumentException("Invalid backup schedule.");
        if (cadence == "weekly" && dayOfWeek is not (>= 0 and <= 6)) throw new ArgumentException("Weekly day required.");
        if (cadence == "daily") dayOfWeek = null;
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, accountId, sessionId, token)) return AccountStateResult.Forbidden;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO backup_global_schedule(schedule_id,updated_by,scope_kind,cadence_kind,day_of_week,time_utc,retention_days,enabled,updated_utc)
VALUES(1,@actor,@scope,@cadence,@day,@time,@retention,@enabled,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE updated_by=VALUES(updated_by),scope_kind=VALUES(scope_kind),cadence_kind=VALUES(cadence_kind),day_of_week=VALUES(day_of_week),time_utc=VALUES(time_utc),retention_days=VALUES(retention_days),enabled=VALUES(enabled),updated_utc=UTC_TIMESTAMP(6)";
            cmd.Parameters.AddWithValue("@actor", accountId.ToString("D")); cmd.Parameters.AddWithValue("@scope", scope); cmd.Parameters.AddWithValue("@cadence", cadence); cmd.Parameters.AddWithValue("@day", (object?)dayOfWeek ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@time", time.ToTimeSpan()); cmd.Parameters.AddWithValue("@retention", retentionDays); cmd.Parameters.AddWithValue("@enabled", enabled);
            await cmd.ExecuteNonQueryAsync(token);
        }
        if (!enabled)
        {
            await using var drop = conn.CreateCommand(); drop.Transaction = tx; drop.CommandText = "DELETE FROM website_backup_schedules WHERE inherited=1"; await drop.ExecuteNonQueryAsync(token);
        }
        else
        {
            // Re-point the websites that already inherit, then add the ones that have no schedule at all (first 5000;
            // the Agent poll adds the rest in small batches).
            await using (var reset = conn.CreateCommand()) { reset.Transaction = tx; reset.CommandText = "DELETE FROM website_backup_schedules WHERE inherited=1"; await reset.ExecuteNonQueryAsync(token); }
            await MaterializeInheritedAsync(conn, tx, null, 5000, token);
        }
        await AuditAsync(conn, tx, accountId, "backup.global-schedule.update", "global", Guid.NewGuid(), token);
        await tx.CommitAsync(token); return AccountStateResult.Success;
    }

    // Gives every website that has no schedule row a copy of the global default (inherited=1). Each website gets a
    // deterministic start offset of up to an hour so a large fleet does not start all backups in the same minute.
    internal static async Task MaterializeInheritedAsync(MySqlConnection conn, MySqlTransaction tx, string? serverId, int max, CancellationToken token)
    {
        string scope, cadence; int? day; TimeOnly time; int retention; Guid actor;
        await using (var g = conn.CreateCommand())
        {
            g.Transaction = tx; g.CommandText = "SELECT scope_kind,cadence_kind,day_of_week,time_utc,retention_days,updated_by FROM backup_global_schedule WHERE schedule_id=1 AND enabled=1";
            await using var r = await g.ExecuteReaderAsync(token);
            if (!await r.ReadAsync(token)) return;
            scope = r.GetString(0); cadence = r.GetString(1); day = r.IsDBNull(2) ? null : r.GetByte(2); time = TimeOnly.FromTimeSpan(r.GetTimeSpan(3)); retention = r.GetUInt16(4); actor = Guid.Parse(r.GetString(5));
        }
        var sites = new List<Guid>();
        await using (var list = conn.CreateCommand())
        {
            list.Transaction = tx;
            list.CommandText = @"SELECT w.site_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
WHERE w.deprovisioned_utc IS NULL AND (@server IS NULL OR w.server_id=@server) AND NOT EXISTS(SELECT 1 FROM website_backup_schedules s WHERE s.site_id=w.site_id)
ORDER BY w.site_id LIMIT @max FOR UPDATE SKIP LOCKED";
            list.Parameters.AddWithValue("@server", (object?)serverId ?? DBNull.Value); list.Parameters.AddWithValue("@max", max);
            await using var r = await list.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) sites.Add(Guid.Parse(r.GetString(0)));
        }
        foreach (var site in sites)
        {
            var siteTime = StaggeredTime(site, time);
            await using var insert = conn.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = @"INSERT IGNORE INTO website_backup_schedules(site_id,updated_by,scope_kind,cadence_kind,day_of_week,time_utc,retention_days,enabled,inherited,next_run_utc,last_enqueued_utc,updated_utc)
VALUES(@site,@actor,@scope,@cadence,@day,@time,@retention,1,1,@next,NULL,UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@site", site.ToString("D")); insert.Parameters.AddWithValue("@actor", actor.ToString("D")); insert.Parameters.AddWithValue("@scope", scope); insert.Parameters.AddWithValue("@cadence", cadence);
            insert.Parameters.AddWithValue("@day", (object?)day ?? DBNull.Value); insert.Parameters.AddWithValue("@time", siteTime.ToTimeSpan()); insert.Parameters.AddWithValue("@retention", retention);
            insert.Parameters.AddWithValue("@next", NextRun(DateTime.UtcNow, cadence, day, siteTime));
            await insert.ExecuteNonQueryAsync(token);
        }
    }

    // "Keep the newest N scheduled backups" (Plesk's "max stored backups"). The backup queued just now counts as one of the N.
    // Older scheduled backups are expired exactly like a user delete (retention date = now; the Agent cleanup removes the files),
    // and never while an operation, a restore waiting for it, or a migration still uses it. Manual and safety backups are never touched.
    internal static async Task ExpireOldScheduledAsync(MySqlConnection conn, MySqlTransaction tx, Guid siteId, int keep, CancellationToken token)
    {
        var surplus = new List<Guid>();
        await using (var list = conn.CreateCommand())
        {
            list.Transaction = tx;
            list.CommandText = @"SELECT b.backup_id FROM hosting_backup_sets b WHERE b.site_id=@site AND b.origin='scheduled' AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6) AND b.artifact_backup_id IS NULL
AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE (o.backup_id=b.backup_id OR o.requires_backup_id=b.backup_id) AND o.state IN('queued','leased','needsAttention'))
AND NOT EXISTS(SELECT 1 FROM hosting_migrations m WHERE m.source_backup_id=b.backup_id AND m.state NOT IN ('rolledBack','cancelled'))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 200 OFFSET @offset";
            list.Parameters.AddWithValue("@site", siteId.ToString("D")); list.Parameters.AddWithValue("@offset", Math.Max(0, keep - 1));
            await using var r = await list.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) surplus.Add(Guid.Parse(r.GetString(0)));
        }
        foreach (var id in surplus)
        {
            await using var expire = conn.CreateCommand(); expire.Transaction = tx;
            expire.CommandText = "UPDATE hosting_backup_sets SET retention_until_utc=UTC_TIMESTAMP(6) WHERE backup_id=@backup AND origin='scheduled' AND state='ready'";
            expire.Parameters.AddWithValue("@backup", id.ToString("D")); await expire.ExecuteNonQueryAsync(token);
            await AuditAsync(conn, tx, Guid.Empty, "backup.keep-count.expired", id.ToString("D"), Guid.NewGuid(), token);
        }
    }

    // Offset 0..59 minutes, never crossing midnight (so a weekly day of week stays valid).
    internal static TimeOnly StaggeredTime(Guid siteId, TimeOnly time)
    {
        var minutesLeft = Math.Max(1, 24 * 60 - (time.Hour * 60 + time.Minute));
        var span = Math.Min(60, minutesLeft);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(siteId.ToString("D")));
        var offset = (int)(BitConverter.ToUInt32(hash, 0) % (uint)span);
        return time.AddMinutes(offset);
    }
}
