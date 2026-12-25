using MySqlConnector;

namespace Esc.Panel.Data;

// A NULL limit is unlimited ("không giới hạn").
public sealed record ResellerPlanLimits(long? MaxCustomers, long? MaxSubscriptions, long? MaxWebsites, long? MaxDomains,
    long? MaxDatabases, long? MaxTransferAccounts, long? DiskQuotaMb, long? BandwidthQuotaMbMonth);
public sealed record ResellerPlanPermissions(bool CreateWebsites, bool ManageDomains, bool ManageDatabases, bool ManageFtp);
public sealed record ResellerPlanSummary(Guid PlanId, string PlanCode, string DisplayName, bool Enabled, ResellerPlanLimits Limits,
    string OverusePolicy, ResellerPlanPermissions Permissions, DateTime UpdatedUtc, int ResellerCount);
public sealed record ResellerUsageLine(string Resource, long Used, long? Limit);
public sealed record ResellerPlanAssignResult(string Outcome, string? FromPlan, string? ToPlan, IReadOnlyList<ResellerUsageLine> Overuse);

public enum ResellerResource { Customers, Subscriptions, Websites, Domains, Databases, TransferAccounts }

public sealed class MariaDbResellerPlanStore(string connectionString)
{
    private const string Columns = @"p.plan_id,p.plan_code,p.display_name,p.enabled,p.max_customers,p.max_subscriptions,p.max_websites,
p.max_domains,p.max_databases,p.max_transfer_accounts,p.disk_quota_mb,p.bandwidth_quota_mb_month,p.overuse_policy,
p.allow_create_websites,p.allow_manage_domains,p.allow_manage_databases,p.allow_manage_ftp,p.updated_utc";

    internal static ResellerPlanSummary Read(System.Data.Common.DbDataReader r, int resellers) => new(
        Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetBoolean(3),
        new(Nullable(r, 4), Nullable(r, 5), Nullable(r, 6), Nullable(r, 7), Nullable(r, 8), Nullable(r, 9), Nullable(r, 10), Nullable(r, 11)),
        r.GetString(12), new(r.GetBoolean(13), r.GetBoolean(14), r.GetBoolean(15), r.GetBoolean(16)),
        DateTime.SpecifyKind(r.GetDateTime(17), DateTimeKind.Utc), resellers);
    private static long? Nullable(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i));

    public async Task<IReadOnlyList<ResellerPlanSummary>?> ListAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT " + Columns + ",(SELECT COUNT(*) FROM reseller_plan_links l WHERE l.reseller_plan_id=p.plan_id) FROM reseller_plans p ORDER BY p.display_name,p.plan_code";
        var result = new List<ResellerPlanSummary>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token)) result.Add(Read(r, checked((int)r.GetInt64(18))));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, Guid PlanId)> CreateAsync(Guid actorId, Guid sessionId, string? code, string? name, ResellerPlanLimits limits,
        string? policy, ResellerPlanPermissions permissions, CancellationToken token = default)
    {
        Validate(code, name, limits, policy);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        var id = Guid.NewGuid();
        try { await WriteAsync(conn, tx, id, code!, name!, true, limits, policy!, permissions, insert: true, token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        await AuditAsync(conn, tx, actorId, id.ToString("D"), "reseller.plan.create", token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<AccountStateResult> UpdateAsync(Guid actorId, Guid sessionId, Guid planId, string? code, string? name, bool enabled, ResellerPlanLimits limits,
        string? policy, ResellerPlanPermissions permissions, CancellationToken token = default)
    {
        if (planId == Guid.Empty) throw new ArgumentException("Invalid plan.");
        Validate(code, name, limits, policy);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        if (await ScalarAsync(conn, tx, "SELECT plan_id FROM reseller_plans WHERE plan_id=@p FOR UPDATE", token, ("@p", planId.ToString("D"))) is null) return AccountStateResult.NotFound;
        // An assigned plan stays enabled: disabling would leave resellers on a plan nobody can pick again.
        if (!enabled && Convert.ToInt64(await ScalarAsync(conn, tx, "SELECT COUNT(*) FROM reseller_plan_links WHERE reseller_plan_id=@p", token, ("@p", planId.ToString("D")))) != 0)
            return AccountStateResult.Conflict;
        try { await WriteAsync(conn, tx, planId, code!, name!, enabled, limits, policy!, permissions, insert: false, token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }
        await AuditAsync(conn, tx, actorId, planId.ToString("D"), "reseller.plan.update", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // A plan that resellers use cannot be removed: Conflict. Reassign them first.
    public async Task<AccountStateResult> DeleteAsync(Guid actorId, Guid sessionId, Guid planId, CancellationToken token = default)
    {
        if (planId == Guid.Empty) throw new ArgumentException("Invalid plan.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        if (await ScalarAsync(conn, tx, "SELECT plan_id FROM reseller_plans WHERE plan_id=@p FOR UPDATE", token, ("@p", planId.ToString("D"))) is null) return AccountStateResult.NotFound;
        if (Convert.ToInt64(await ScalarAsync(conn, tx, "SELECT COUNT(*) FROM reseller_plan_links WHERE reseller_plan_id=@p", token, ("@p", planId.ToString("D")))) != 0) return AccountStateResult.Conflict;
        await using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM reseller_plans WHERE plan_id=@p";
        del.Parameters.AddWithValue("@p", planId.ToString("D"));
        await del.ExecuteNonQueryAsync(token);
        await AuditAsync(conn, tx, actorId, planId.ToString("D"), "reseller.plan.delete", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    /// <summary>
    /// Assigns (planId) or clears (null) the reseller plan of a reseller account. A plan whose limits are below what the
    /// reseller already uses is allowed, as in Plesk, but only after the caller confirms the overuse; dryRun reports it and
    /// writes nothing. Returns null when the caller is not an active administrator.
    /// </summary>
    public async Task<ResellerPlanAssignResult?> AssignAsync(Guid actorId, Guid sessionId, Guid resellerId, Guid? planId, bool dryRun, bool confirmOveruse, CancellationToken token = default)
    {
        if (resellerId == Guid.Empty || planId == Guid.Empty) throw new ArgumentException("Invalid reseller plan.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        ResellerPlanAssignResult Out(string outcome, string? from = null, string? to = null, IReadOnlyList<ResellerUsageLine>? over = null) => new(outcome, from, to, over ?? []);
        var role = await ScalarAsync(conn, tx, "SELECT role_name FROM panel_accounts WHERE account_id=@a FOR UPDATE", token, ("@a", resellerId.ToString("D")));
        if (role is null) return Out("notFound");
        if ((string)role != "Reseller") return Out("notReseller");
        var from = await ScalarAsync(conn, tx, "SELECT p.display_name FROM reseller_plan_links l JOIN reseller_plans p ON p.plan_id=l.reseller_plan_id WHERE l.account_id=@a FOR UPDATE", token, ("@a", resellerId.ToString("D"))) as string;
        if (planId is null)
        {
            if (from is null) return Out("unchanged");
            if (dryRun) return Out("wouldClear", from);
            await ExecAsync(conn, tx, "DELETE FROM reseller_plan_links WHERE account_id=@a", token, ("@a", resellerId.ToString("D")));
            await AuditAsync(conn, tx, actorId, resellerId.ToString("D"), "reseller.plan.clear", token);
            await tx.CommitAsync(token);
            return Out("cleared", from);
        }
        ResellerPlanSummary? plan = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + Columns + ",0 FROM reseller_plans p WHERE p.plan_id=@p AND p.enabled=1 FOR UPDATE";
            cmd.Parameters.AddWithValue("@p", planId.Value.ToString("D"));
            await using var r = await cmd.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token)) plan = Read(r, 0);
        }
        if (plan is null) return Out("planUnavailable", from);
        var current = await ScalarAsync(conn, tx, "SELECT reseller_plan_id FROM reseller_plan_links WHERE account_id=@a", token, ("@a", resellerId.ToString("D"))) as string;
        if (current == planId.Value.ToString("D")) return Out("unchanged", from, plan.DisplayName);
        var over = MariaDbResellerLimits.Overuse(await MariaDbResellerLimits.UsageAsync(conn, tx, resellerId, token), plan.Limits);
        if (dryRun) return Out("wouldChange", from, plan.DisplayName, over);
        if (over.Count > 0 && !confirmOveruse) return Out("overuse", from, plan.DisplayName, over);
        await ExecAsync(conn, tx, "INSERT INTO reseller_plan_links (account_id,reseller_plan_id,assigned_utc) VALUES (@a,@p,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE reseller_plan_id=VALUES(reseller_plan_id),assigned_utc=VALUES(assigned_utc)",
            token, ("@a", resellerId.ToString("D")), ("@p", planId.Value.ToString("D")));
        await AuditAsync(conn, tx, actorId, resellerId.ToString("D"), "reseller.plan.set", token);
        await tx.CommitAsync(token);
        return Out("changed", from, plan.DisplayName, over);
    }

    private static void Validate(string? code, string? name, ResellerPlanLimits l, string? policy)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 64 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            throw new ArgumentException("Invalid plan code.");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl)) throw new ArgumentException("Invalid plan name.");
        if (policy is not ("block" or "notify")) throw new ArgumentException("Invalid overuse policy.");
        foreach (var value in new[] { l.MaxCustomers, l.MaxSubscriptions, l.MaxWebsites, l.MaxDomains, l.MaxDatabases, l.MaxTransferAccounts })
            if (value is < 0 or > 1_000_000) throw new ArgumentException("Invalid limit.");
        foreach (var value in new[] { l.DiskQuotaMb, l.BandwidthQuotaMbMonth })
            if (value is < 0 or > 1_000_000_000_000) throw new ArgumentException("Invalid limit.");
    }

    private static async Task WriteAsync(MySqlConnection conn, MySqlTransaction tx, Guid id, string code, string name, bool enabled, ResellerPlanLimits l, string policy,
        ResellerPlanPermissions p, bool insert, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = insert
            ? @"INSERT INTO reseller_plans (plan_id,plan_code,display_name,enabled,max_customers,max_subscriptions,max_websites,max_domains,max_databases,max_transfer_accounts,
disk_quota_mb,bandwidth_quota_mb_month,overuse_policy,allow_create_websites,allow_manage_domains,allow_manage_databases,allow_manage_ftp,created_utc,updated_utc)
VALUES (@id,@code,@name,@enabled,@c,@s,@w,@d,@db,@ftp,@disk,@bw,@policy,@pw,@pd,@pdb,@pf,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))"
            : @"UPDATE reseller_plans SET plan_code=@code,display_name=@name,enabled=@enabled,max_customers=@c,max_subscriptions=@s,max_websites=@w,max_domains=@d,max_databases=@db,
max_transfer_accounts=@ftp,disk_quota_mb=@disk,bandwidth_quota_mb_month=@bw,overuse_policy=@policy,allow_create_websites=@pw,allow_manage_domains=@pd,
allow_manage_databases=@pdb,allow_manage_ftp=@pf,updated_utc=UTC_TIMESTAMP(6) WHERE plan_id=@id";
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@name", name.Trim());
        cmd.Parameters.AddWithValue("@enabled", enabled);
        cmd.Parameters.AddWithValue("@c", (object?)l.MaxCustomers ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@s", (object?)l.MaxSubscriptions ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@w", (object?)l.MaxWebsites ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@d", (object?)l.MaxDomains ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@db", (object?)l.MaxDatabases ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ftp", (object?)l.MaxTransferAccounts ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@disk", (object?)l.DiskQuotaMb ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@bw", (object?)l.BandwidthQuotaMbMonth ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@policy", policy);
        cmd.Parameters.AddWithValue("@pw", p.CreateWebsites);
        cmd.Parameters.AddWithValue("@pd", p.ManageDomains);
        cmd.Parameters.AddWithValue("@pdb", p.ManageDatabases);
        cmd.Parameters.AddWithValue("@pf", p.ManageFtp);
        await cmd.ExecuteNonQueryAsync(token);
    }

    internal static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
        if (await ScalarAsync(conn, tx, "SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE", token, ("@a", actorId.ToString("D"))) is null) return false;
        return await ScalarAsync(conn, tx, "SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE", token,
            ("@a", actorId.ToString("D")), ("@s", sessionId.ToString("D"))) is not null;
    }

    internal static async Task<object?> ScalarAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Key, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        var value1 = await cmd.ExecuteScalarAsync(token);
        return value1 is DBNull ? null : value1;
    }

    private static async Task ExecAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Key, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, string target, string action, CancellationToken token) =>
        ExecAsync(conn, tx, "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@e,UTC_TIMESTAMP(6),@a,@n,@t,'success',@c)", token,
            ("@e", Guid.NewGuid().ToString("D")), ("@a", actor.ToString("D")), ("@n", action), ("@t", target), ("@c", Guid.NewGuid().ToString("D")));
}

/// <summary>
/// Enforcement of a reseller's plan. A tenant belongs to a reseller through account_tenants; every enabled reseller with a
/// plan that owns the tenant is checked. Resellers without a plan are unlimited, as before. The link row is locked so
/// concurrent creations for one reseller are serialized and the counts below are current reads.
/// </summary>
internal static class MariaDbResellerLimits
{
    internal sealed record Usage(long Customers, long Subscriptions, long Websites, long Domains, long Databases, long TransferAccounts, long DiskBytes, long BandwidthBytes);

    private const string Tenants = "(SELECT tenant_id FROM account_tenants WHERE account_id=@a)";

    internal static async Task<Usage> UsageAsync(MySqlConnection conn, MySqlTransaction tx, Guid resellerId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"SELECT
(SELECT COUNT(*) FROM account_tenants WHERE account_id=@a),
(SELECT COUNT(*) FROM hosting_subscriptions s WHERE s.tenant_id IN {Tenants} AND s.removed_utc IS NULL),
(SELECT COUNT(*) FROM hosting_websites w WHERE w.tenant_id IN {Tenants} AND w.deprovisioned_utc IS NULL),
(SELECT COUNT(*) FROM hosting_domains d JOIN hosting_websites w ON w.site_id=d.site_id WHERE w.tenant_id IN {Tenants} AND w.deprovisioned_utc IS NULL),
(SELECT COUNT(*) FROM website_databases b JOIN hosting_websites w ON w.site_id=b.site_id WHERE w.tenant_id IN {Tenants} AND w.deprovisioned_utc IS NULL AND b.state<>'deleted'),
(SELECT COUNT(*) FROM website_transfer_access t JOIN hosting_websites w ON w.site_id=t.site_id WHERE w.tenant_id IN {Tenants} AND w.deprovisioned_utc IS NULL),
(SELECT COALESCE(SUM(u.disk_bytes),0) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.tenant_id IN {Tenants}),
(SELECT COALESCE(SUM(CASE WHEN u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes ELSE 0 END),0)
 FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.tenant_id IN {Tenants})";
        cmd.Parameters.AddWithValue("@a", resellerId.ToString("D"));
        await using var r = await cmd.ExecuteReaderAsync(token);
        await r.ReadAsync(token);
        return new(Convert.ToInt64(r.GetValue(0)), Convert.ToInt64(r.GetValue(1)), Convert.ToInt64(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)),
            Convert.ToInt64(r.GetValue(4)), Convert.ToInt64(r.GetValue(5)), Convert.ToInt64(r.GetValue(6)), Convert.ToInt64(r.GetValue(7)));
    }

    private const long Mb = 1024L * 1024L;

    /// <summary>Every resource with its usage and limit, for the reseller page.</summary>
    internal static IReadOnlyList<ResellerUsageLine> Lines(Usage u, ResellerPlanLimits? l) => new ResellerUsageLine[]
    {
        new("customers", u.Customers, l?.MaxCustomers), new("subscriptions", u.Subscriptions, l?.MaxSubscriptions),
        new("websites", u.Websites, l?.MaxWebsites), new("domains", u.Domains, l?.MaxDomains),
        new("databases", u.Databases, l?.MaxDatabases), new("transferAccounts", u.TransferAccounts, l?.MaxTransferAccounts),
        new("diskMb", u.DiskBytes / Mb, l?.DiskQuotaMb), new("bandwidthMbMonth", u.BandwidthBytes / Mb, l?.BandwidthQuotaMbMonth)
    };

    /// <summary>The resources already above a plan's limit (used greater than the limit).</summary>
    internal static IReadOnlyList<ResellerUsageLine> Overuse(Usage u, ResellerPlanLimits l) =>
        Lines(u, l).Where(x => x.Limit is { } limit && x.Used > limit).ToList();

    private sealed record Plan(Guid Account, ResellerPlanLimits Limits, bool Block, ResellerPlanPermissions Permissions);

    private static async Task<List<Plan>> PlansAsync(MySqlConnection conn, MySqlTransaction tx, string where, CancellationToken token, params (string, object)[] args)
    {
        var plans = new List<Plan>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $@"SELECT l.account_id,p.max_customers,p.max_subscriptions,p.max_websites,p.max_domains,p.max_databases,p.max_transfer_accounts,p.disk_quota_mb,
p.bandwidth_quota_mb_month,p.overuse_policy,p.allow_create_websites,p.allow_manage_domains,p.allow_manage_databases,p.allow_manage_ftp
FROM reseller_plan_links l JOIN reseller_plans p ON p.plan_id=l.reseller_plan_id
JOIN panel_accounts a ON a.account_id=l.account_id AND a.role_name='Reseller' AND a.enabled=1
WHERE {where} ORDER BY l.account_id FOR UPDATE";
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
            await using var r = await cmd.ExecuteReaderAsync(token);
            long? N(int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i));
            while (await r.ReadAsync(token))
                plans.Add(new(Guid.Parse(r.GetString(0)), new(N(1), N(2), N(3), N(4), N(5), N(6), N(7), N(8)), r.GetString(9) == "block",
                    new(r.GetBoolean(10), r.GetBoolean(11), r.GetBoolean(12), r.GetBoolean(13))));
        }
        return plans;
    }

    private static long? LimitOf(ResellerPlanLimits l, ResellerResource r) => r switch
    {
        ResellerResource.Customers => l.MaxCustomers, ResellerResource.Subscriptions => l.MaxSubscriptions, ResellerResource.Websites => l.MaxWebsites,
        ResellerResource.Domains => l.MaxDomains, ResellerResource.Databases => l.MaxDatabases, _ => l.MaxTransferAccounts
    };

    private static long UsedOf(Usage u, ResellerResource r) => r switch
    {
        ResellerResource.Customers => u.Customers, ResellerResource.Subscriptions => u.Subscriptions, ResellerResource.Websites => u.Websites,
        ResellerResource.Domains => u.Domains, ResellerResource.Databases => u.Databases, _ => u.TransferAccounts
    };

    private static bool PermissionOf(ResellerPlanPermissions p, ResellerResource r) => r switch
    {
        ResellerResource.Websites => p.CreateWebsites, ResellerResource.Domains => p.ManageDomains, ResellerResource.Databases => p.ManageDatabases,
        ResellerResource.TransferAccounts => p.ManageFtp, _ => true
    };

    private static bool Allows(Plan plan, Usage usage, ResellerResource resource, int additional, Guid? actor)
    {
        // Permissions bind the reseller's own session only; an administrator acting in the tenant is not restricted by them.
        if (actor == plan.Account && !PermissionOf(plan.Permissions, resource)) return false;
        if (!plan.Block) return true;
        if (LimitOf(plan.Limits, resource) is { } limit && UsedOf(usage, resource) + additional > limit) return false;
        // Measured disk or traffic above the plan blocks every new item until the reseller is back under it.
        if (plan.Limits.DiskQuotaMb is { } disk && usage.DiskBytes > disk * Mb) return false;
        if (plan.Limits.BandwidthQuotaMbMonth is { } bw && usage.BandwidthBytes > bw * Mb) return false;
        return true;
    }

    /// <summary>May one more item of the resource be added to this tenant? actor is the signed-in account, if any.</summary>
    internal static async Task<bool> AllowsAsync(MySqlConnection conn, MySqlTransaction tx, string tenantId, ResellerResource resource, Guid? actor, CancellationToken token)
    {
        var plans = await PlansAsync(conn, tx, "l.account_id IN (SELECT account_id FROM account_tenants WHERE tenant_id=@t)", token, ("@t", tenantId));
        foreach (var plan in plans)
            if (!Allows(plan, await UsageAsync(conn, tx, plan.Account, token), resource, 1, actor)) return false;
        return true;
    }

    /// <summary>May the reseller take on this many more customers (tenants)?</summary>
    internal static async Task<bool> AllowsCustomersAsync(MySqlConnection conn, MySqlTransaction tx, Guid resellerId, int additional, CancellationToken token)
    {
        var plans = await PlansAsync(conn, tx, "l.account_id=@a", token, ("@a", resellerId.ToString("D")));
        foreach (var plan in plans)
            if (!Allows(plan, await UsageAsync(conn, tx, plan.Account, token), ResellerResource.Customers, additional, null)) return false;
        return true;
    }
}
