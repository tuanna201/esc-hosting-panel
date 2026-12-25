using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record AddonLimits(int ExtraWebsites, int ExtraDomainsPerSite, int ExtraDatabasesPerSite, int ExtraBackupSetsPerSite, int ExtraScheduledTasksPerSite,
    int ExtraTransferAccountsPerSite, long ExtraDiskMb, long ExtraBandwidthMbMonth, long ExtraDatabaseMb, bool GrantPhp, bool GrantAspnet, bool GrantSsl);
public sealed record AddonSummary(Guid AddonId, string AddonCode, string DisplayName, bool Enabled, AddonLimits Limits, int Subscriptions);
public sealed record SubscriptionAddon(Guid AddonId, int Quantity);

// Admin catalog of add-ons and their assignment to subscriptions. Effective limits are applied in MariaDbHostingQuota when AddOnsEnabled is on.
public sealed class MariaDbAddonStore(string connectionString)
{
    public const int MaxQuantity = 20;
    private const long MaxMb = 10_485_760;

    public static void Validate(string? code, string? name, AddonLimits l)
    {
        if (code is not { Length: >= 1 and <= 64 } || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ||
            name is not { Length: >= 1 and <= 128 } || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) throw new ArgumentException("Invalid add-on.");
        int[] small = [l.ExtraWebsites, l.ExtraDomainsPerSite, l.ExtraDatabasesPerSite, l.ExtraBackupSetsPerSite, l.ExtraScheduledTasksPerSite, l.ExtraTransferAccountsPerSite];
        long[] big = [l.ExtraDiskMb, l.ExtraBandwidthMbMonth, l.ExtraDatabaseMb];
        if (small.Any(v => v is < 0 or > 1000) || big.Any(v => v is < 0 or > MaxMb)) throw new ArgumentException("Add-on limit out of range.");
        if (small.All(v => v == 0) && big.All(v => v == 0) && !l.GrantPhp && !l.GrantAspnet && !l.GrantSsl) throw new ArgumentException("An add-on must add something.");
    }

    public async Task<IReadOnlyList<AddonSummary>?> ListAsync(Guid actor, Guid session, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbServicePlanStore.AuthorizeAdminAsync(conn, tx, actor, session, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT a.addon_id,a.addon_code,a.display_name,a.enabled,a.extra_websites,a.extra_domains_per_site,a.extra_databases_per_site,a.extra_backup_sets_per_site,
a.extra_scheduled_tasks_per_site,a.extra_transfer_accounts_per_site,a.extra_disk_mb,a.extra_bandwidth_mb_month,a.extra_database_mb,a.grant_php,a.grant_aspnet,a.grant_ssl,
(SELECT COUNT(*) FROM subscription_addons sa WHERE sa.addon_id=a.addon_id) FROM service_addons a ORDER BY a.addon_code";
        var rows = new List<AddonSummary>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token))
                rows.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetBoolean(3),
                    new(r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetBoolean(13), r.GetBoolean(14), r.GetBoolean(15)),
                    Convert.ToInt32(r.GetValue(16))));
        await tx.CommitAsync(token);
        return rows;
    }

    // addonId null = create. Returns Conflict for a duplicate code, NotFound for an unknown id.
    public async Task<(AccountStateResult Result, Guid AddonId)> SaveAsync(Guid actor, Guid session, Guid? addonId, string? code, string? name, bool enabled, AddonLimits l, CancellationToken token = default)
    {
        Validate(code, name, l);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbServicePlanStore.AuthorizeAdminAsync(conn, tx, actor, session, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        var id = addonId ?? Guid.NewGuid();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = addonId is null
                ? @"INSERT INTO service_addons(addon_id,addon_code,display_name,enabled,extra_websites,extra_domains_per_site,extra_databases_per_site,extra_backup_sets_per_site,extra_scheduled_tasks_per_site,extra_transfer_accounts_per_site,extra_disk_mb,extra_bandwidth_mb_month,extra_database_mb,grant_php,grant_aspnet,grant_ssl,created_utc,updated_utc)
VALUES(@id,@code,@name,@en,@w,@d,@db,@b,@s,@t,@disk,@bw,@dbm,@php,@asp,@ssl,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))"
                : @"UPDATE service_addons SET addon_code=@code,display_name=@name,enabled=@en,extra_websites=@w,extra_domains_per_site=@d,extra_databases_per_site=@db,extra_backup_sets_per_site=@b,extra_scheduled_tasks_per_site=@s,extra_transfer_accounts_per_site=@t,extra_disk_mb=@disk,extra_bandwidth_mb_month=@bw,extra_database_mb=@dbm,grant_php=@php,grant_aspnet=@asp,grant_ssl=@ssl,updated_utc=UTC_TIMESTAMP(6) WHERE addon_id=@id";
            cmd.Parameters.AddWithValue("@id", id.ToString("D")); cmd.Parameters.AddWithValue("@code", code); cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@en", enabled ? 1 : 0); cmd.Parameters.AddWithValue("@w", l.ExtraWebsites); cmd.Parameters.AddWithValue("@d", l.ExtraDomainsPerSite);
            cmd.Parameters.AddWithValue("@db", l.ExtraDatabasesPerSite); cmd.Parameters.AddWithValue("@b", l.ExtraBackupSetsPerSite); cmd.Parameters.AddWithValue("@s", l.ExtraScheduledTasksPerSite);
            cmd.Parameters.AddWithValue("@t", l.ExtraTransferAccountsPerSite); cmd.Parameters.AddWithValue("@disk", l.ExtraDiskMb); cmd.Parameters.AddWithValue("@bw", l.ExtraBandwidthMbMonth);
            cmd.Parameters.AddWithValue("@dbm", l.ExtraDatabaseMb); cmd.Parameters.AddWithValue("@php", l.GrantPhp ? 1 : 0); cmd.Parameters.AddWithValue("@asp", l.GrantAspnet ? 1 : 0); cmd.Parameters.AddWithValue("@ssl", l.GrantSsl ? 1 : 0);
            try { if (await cmd.ExecuteNonQueryAsync(token) != 1 && addonId is not null) return (AccountStateResult.NotFound, Guid.Empty); }
            catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        }
        await AuditAsync(conn, tx, actor, addonId is null ? "addon.create" : "addon.update", id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<IReadOnlyList<SubscriptionAddon>?> ForSubscriptionAsync(Guid actor, Guid session, Guid subscriptionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbServicePlanStore.AuthorizeAdminAsync(conn, tx, actor, session, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT addon_id,quantity FROM subscription_addons WHERE subscription_id=@s ORDER BY addon_id";
        cmd.Parameters.AddWithValue("@s", subscriptionId.ToString("D"));
        var rows = new List<SubscriptionAddon>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token)) rows.Add(new(Guid.Parse(r.GetString(0)), r.GetInt32(1)));
        await tx.CommitAsync(token);
        return rows;
    }

    // Replaces the whole set. Only enabled add-ons can be assigned; already-assigned disabled ones may be kept.
    public async Task<AccountStateResult> SetForSubscriptionAsync(Guid actor, Guid session, Guid subscriptionId, IReadOnlyList<SubscriptionAddon> wanted, CancellationToken token = default)
    {
        if (wanted.Count > 20 || wanted.Any(w => w.AddonId == Guid.Empty || w.Quantity is < 1 or > MaxQuantity) || wanted.Select(w => w.AddonId).Distinct().Count() != wanted.Count) throw new ArgumentException("Invalid add-on assignment.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbServicePlanStore.AuthorizeAdminAsync(conn, tx, actor, session, token)) return AccountStateResult.Forbidden;
        await using (var sub = conn.CreateCommand())
        {
            sub.Transaction = tx;
            sub.CommandText = "SELECT 1 FROM hosting_subscriptions WHERE subscription_id=@s FOR UPDATE";
            sub.Parameters.AddWithValue("@s", subscriptionId.ToString("D"));
            if (await sub.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        }
        foreach (var w in wanted)
        {
            await using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT a.enabled OR EXISTS(SELECT 1 FROM subscription_addons x WHERE x.subscription_id=@s AND x.addon_id=a.addon_id) FROM service_addons a WHERE a.addon_id=@a";
            check.Parameters.AddWithValue("@s", subscriptionId.ToString("D"));
            check.Parameters.AddWithValue("@a", w.AddonId.ToString("D"));
            var ok = await check.ExecuteScalarAsync(token);
            if (ok is null) return AccountStateResult.NotFound;
            if (Convert.ToInt32(ok) == 0) return AccountStateResult.Conflict;
        }
        await using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM subscription_addons WHERE subscription_id=@s";
            clear.Parameters.AddWithValue("@s", subscriptionId.ToString("D"));
            await clear.ExecuteNonQueryAsync(token);
        }
        foreach (var w in wanted)
        {
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO subscription_addons(subscription_id,addon_id,quantity,added_utc) VALUES(@s,@a,@q,UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@s", subscriptionId.ToString("D"));
            insert.Parameters.AddWithValue("@a", w.AddonId.ToString("D"));
            insert.Parameters.AddWithValue("@q", w.Quantity);
            await insert.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn, tx, actor, "addon.assign", subscriptionId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, string action, Guid target, CancellationToken token)
    {
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@e,UTC_TIMESTAMP(6),@a,@act,@t,'success',@t)";
        audit.Parameters.AddWithValue("@e", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@a", actor.ToString("D"));
        audit.Parameters.AddWithValue("@act", action);
        audit.Parameters.AddWithValue("@t", target.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
    }
}
