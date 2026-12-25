using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record SubscriptionOwnerChangeResult(Guid SubscriptionId, string Outcome);

/// <summary>
/// Moves a subscription (and its websites) to another tenant in the catalog only. Files, IIS identities, FTP logins and
/// databases are keyed by subscription/site id, never by tenant (see docs/subscription-owner-change.md), so nothing on
/// the server changes. OFF unless ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE=1.
/// </summary>
public sealed class MariaDbSubscriptionOwnerStore(string connectionString, bool enabled)
{
    public bool Enabled => enabled;

    public async Task<SubscriptionOwnerChangeResult?> ChangeOwnerAsync(Guid accountId, Guid sessionId, Guid subscriptionId, string? newTenantId, CancellationToken token = default)
    {
        if (subscriptionId == Guid.Empty || accountId == Guid.Empty || sessionId == Guid.Empty || string.IsNullOrWhiteSpace(newTenantId) || newTenantId.Length > 128)
            throw new ArgumentException("Invalid owner change.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await IsActiveAdminAsync(conn, tx, accountId, sessionId, token)) return null;
        SubscriptionOwnerChangeResult R(string outcome) => new(subscriptionId, outcome);
        if (!enabled) return R("disabled");

        string oldTenant;
        await using (var sub = conn.CreateCommand())
        {
            sub.Transaction = tx;
            sub.CommandText = "SELECT tenant_id,removal_state,removed_utc,external_source FROM hosting_subscriptions WHERE subscription_id=@id FOR UPDATE";
            sub.Parameters.AddWithValue("@id", subscriptionId.ToString("D"));
            await using var r = await sub.ExecuteReaderAsync(token);
            if (!await r.ReadAsync(token) || !r.IsDBNull(2)) return R("notFound");
            if (!r.IsDBNull(1)) return R("removing");
            if (!r.IsDBNull(3)) return R("externalLinked");
            oldTenant = r.GetString(0);
        }
        if (string.Equals(oldTenant, newTenantId, StringComparison.Ordinal)) return R("sameOwner");
        if (await Scalar(conn, tx, "SELECT tenant_id FROM panel_tenants WHERE tenant_id=@t FOR UPDATE", token, ("@t", newTenantId)) is null) return R("tenantNotFound");

        var sites = new List<(string Id, string Name, string Server, int Layout, bool Live)>();
        await using (var s = conn.CreateCommand())
        {
            s.Transaction = tx;
            s.CommandText = "SELECT site_id,site_name,server_id,storage_layout_version,deprovisioned_utc IS NULL FROM hosting_websites WHERE subscription_id=@id ORDER BY site_id FOR UPDATE";
            s.Parameters.AddWithValue("@id", subscriptionId.ToString("D"));
            await using var r = await s.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) sites.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4)));
        }
        if (sites.Any(x => x.Live && x.Layout != 2)) return R("legacyLayout");

        var busy = Convert.ToInt64(await Scalar(conn, tx, @"SELECT
(SELECT COUNT(*) FROM provisioning_jobs WHERE subscription_id=@id AND state IN('queued','leased'))
+(SELECT COUNT(*) FROM website_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@id AND o.state IN('queued','leased','needsAttention'))
+(SELECT COUNT(*) FROM hosting_backup_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@id AND o.state IN('queued','leased','needsAttention'))
+(SELECT COUNT(*) FROM website_file_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@id AND o.state IN('queued','leased','needsAttention'))
+(SELECT COUNT(*) FROM hosting_migrations WHERE (target_subscription_id=@id OR source_site_id IN(SELECT site_id FROM hosting_websites WHERE subscription_id=@id)) AND state IN('prepared','provisioning','restoring','awaitingVerification','needsAttention'))", token, ("@id", subscriptionId.ToString("D"))) ?? 0);
        if (busy != 0) return R("busy");

        foreach (var site in sites)
            if (Convert.ToInt64(await Scalar(conn, tx, "SELECT COUNT(*) FROM hosting_websites WHERE tenant_id=@t AND site_name=@n", token, ("@t", newTenantId), ("@n", site.Name)) ?? 0) != 0)
                return R("nameConflict");
        foreach (var server in sites.Where(x => x.Live).Select(x => x.Server).Distinct())
            if (await Scalar(conn, tx, "SELECT tenant_id FROM tenant_servers WHERE tenant_id=@t AND server_id=@s", token, ("@t", newTenantId), ("@s", server)) is null)
                return R("serverNotAssigned");

        // The new owner's reseller may not be over its subscription limit.
        if (!await MariaDbResellerLimits.AllowsAsync(conn, tx, newTenantId, ResellerResource.Subscriptions, null, token)) return R("resellerLimit");

        // provisioning_jobs.tenant_id must follow the website: catalog joins require j.tenant_id=w.tenant_id.
        await Exec(conn, tx, "UPDATE provisioning_jobs SET tenant_id=@t WHERE subscription_id=@id", token, ("@t", newTenantId), ("@id", subscriptionId.ToString("D")));
        await Exec(conn, tx, "UPDATE hosting_websites SET tenant_id=@t WHERE subscription_id=@id", token, ("@t", newTenantId), ("@id", subscriptionId.ToString("D")));
        await Exec(conn, tx, "UPDATE hosting_subscriptions SET tenant_id=@t,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@id", token, ("@t", newTenantId), ("@id", subscriptionId.ToString("D")));
        await Exec(conn, tx, "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@e,UTC_TIMESTAMP(6),@a,'hosting.subscription.owner.changed',@s,'success',@c)", token,
            ("@e", Guid.NewGuid().ToString("D")), ("@a", accountId.ToString("D")), ("@s", subscriptionId.ToString("D")), ("@c", Guid.NewGuid().ToString("D")));
        await tx.CommitAsync(token);
        return R("changed");
    }

    private static async Task<object?> Scalar(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        var value = await c.ExecuteScalarAsync(token);
        return value is DBNull ? null : value;
    }

    private static async Task Exec(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> IsActiveAdminAsync(MySqlConnection conn, MySqlTransaction tx, Guid account, Guid session, CancellationToken token)
    {
        if (await Scalar(conn, tx, "SELECT account_id FROM panel_accounts WHERE account_id=@a AND role_name='Admin' AND enabled=1 FOR UPDATE", token, ("@a", account.ToString("D"))) is null) return false;
        return await Scalar(conn, tx, "SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE", token, ("@a", account.ToString("D")), ("@s", session.ToString("D"))) is not null;
    }
}
