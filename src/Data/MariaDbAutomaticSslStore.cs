using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteSslPolicy(string Mode, string Provider, int RenewBeforeDays, DateTime UpdatedUtc);
public sealed record WebsiteSslOrder(Guid OrderId, string Hostname, string Provider, string State, DateTime CreatedUtc, DateTime UpdatedUtc, DateTime? NotAfterUtc, string? CertificateSha256, string? LastErrorCode);
public sealed record WebsiteSslView(WebsiteSslPolicy Policy, IReadOnlyList<WebsiteSslOrder> Orders);
public sealed record AcmeOrderLease(Guid OrderId, Guid LeaseToken, Guid SiteId, string Hostname, string Provider, DateTime ExpiresUtc);
public sealed record AgentAcmeOrderLease(Guid OrderId, Guid LeaseToken, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string Hostname, string Provider, string DocumentRoot, int Port, DateTime ExpiresUtc, string AcmeDirectory = "staging");

public sealed class MariaDbAutomaticSslStore(string connectionString)
{
    public async Task<WebsiteSslView?> GetAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        if (!await SiteExistsAsync(conn, tx, tenantId, siteId, token)) throw new KeyNotFoundException();

        WebsiteSslPolicy policy;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT mode,provider,renew_before_days,updated_utc FROM website_ssl_policies WHERE site_id=@site";
            cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            // Websites created after migration 017 have no policy row until SSL is first switched on: that means "off".
            policy = await reader.ReadAsync(token)
                ? new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc))
                : new("off", "acme-http01", 30, DateTime.UtcNow);
        }

        var orders = new List<WebsiteSslOrder>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT order_id,hostname,provider,state,created_utc,updated_utc,not_after_utc,certificate_sha256,last_error_code FROM website_ssl_orders WHERE site_id=@site ORDER BY created_utc DESC,order_id DESC LIMIT 50";
            cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                orders.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc), DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        await tx.CommitAsync(token);
        return new(policy, orders);
    }

    // Primary hostname of a website the caller may see (null = not authorized). Used by read-only DNS hints.
    public async Task<string?> GetPrimaryHostnameAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT d.hostname FROM hosting_websites w JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
WHERE w.site_id=@site AND w.tenant_id=@tenant AND w.deprovisioned_utc IS NULL";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        return await cmd.ExecuteScalarAsync(token) as string ?? throw new KeyNotFoundException();
    }

    public async Task<(AccountStateResult Result, Guid? OrderId)> SetAutomaticAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, bool enabled, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return (AccountStateResult.Forbidden, null);
        var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenantId,siteId,token);
        if(enabled&&quota is not null&&!quota.AllowSsl)return(AccountStateResult.Conflict,null);

        string? hostname = null;
        var port = 0;
        await using (var site = conn.CreateCommand())
        {
            site.Transaction = tx;
            site.CommandText = @"SELECT d.hostname,j.port
FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id
JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
JOIN hosting_servers s ON s.server_id=w.server_id AND s.platform='windows' AND s.enabled=1
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
WHERE w.site_id=@site AND w.tenant_id=@tenant AND w.deprovisioned_utc IS NULL AND j.state='succeeded'
FOR UPDATE";
            site.Parameters.AddWithValue("@site", siteId.ToString("D"));
            site.Parameters.AddWithValue("@tenant", tenantId);
            await using var reader = await site.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                hostname = reader.GetString(0);
                port = reader.GetInt32(1);
            }
        }
        if (hostname is null) return (AccountStateResult.NotFound, null);
        if (enabled && port != 80) return (AccountStateResult.Conflict, null);

        await using var policy = conn.CreateCommand();
        policy.Transaction = tx;
        policy.CommandText = "INSERT INTO website_ssl_policies (site_id,mode,provider,renew_before_days,updated_utc) VALUES (@site,@mode,'acme-http01',30,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE mode=VALUES(mode),provider='acme-http01',renew_before_days=30,updated_utc=UTC_TIMESTAMP(6)";
        policy.Parameters.AddWithValue("@mode", enabled ? "automatic" : "off");
        policy.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await policy.ExecuteNonQueryAsync(token);

        Guid? orderId = null;
        if (!enabled)
        {
            await using var cancel = conn.CreateCommand();
            cancel.Transaction = tx;
            cancel.CommandText = "UPDATE website_ssl_orders SET state='cancelled',lease_token=NULL,lease_until_utc=NULL,challenge_token=NULL,key_authorization=NULL,last_error_code=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site AND state IN ('queued','validating','finalizing','installing')";
            cancel.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await cancel.ExecuteNonQueryAsync(token);
        }
        if (enabled)
        {
            await using var existing = conn.CreateCommand();
            existing.Transaction = tx;
            existing.CommandText = "SELECT order_id,provider FROM website_ssl_orders WHERE (hostname=@host OR site_id=@site) AND state IN ('queued','validating','finalizing','installing','needsAttention') ORDER BY (state='needsAttention') DESC LIMIT 1 FOR UPDATE";
            existing.Parameters.AddWithValue("@host", hostname.ToLowerInvariant());
            existing.Parameters.AddWithValue("@site", siteId.ToString("D"));
            string? value = null;
            await using (var found = await existing.ExecuteReaderAsync(token))
                if (await found.ReadAsync(token))
                {
                    value = found.GetString(0);
                    // A pending customer certificate upload must finish (or expire) before automatic issuance can take over the hostname.
                    if (found.GetString(1) == "upload") return (AccountStateResult.Conflict, null);
                }
            if (value is not null) orderId = Guid.Parse(value);
            else
            {
                orderId = Guid.NewGuid();
                await using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO website_ssl_orders (order_id,site_id,hostname,provider,state,created_utc,updated_utc) VALUES (@id,@site,@host,'acme-http01','queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                insert.Parameters.AddWithValue("@id", orderId.Value.ToString("D"));
                insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
                insert.Parameters.AddWithValue("@host", hostname.ToLowerInvariant());
                await insert.ExecuteNonQueryAsync(token);
            }
        }

        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@correlation)";
        audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        audit.Parameters.AddWithValue("@action", enabled ? "ssl.automatic.enable" : "ssl.automatic.disable");
        audit.Parameters.AddWithValue("@site", siteId.ToString("D"));
        audit.Parameters.AddWithValue("@correlation", (orderId ?? siteId).ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, orderId);
    }

    public async Task<AcmeOrderLease?> TryClaimOrderAsync(CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        Guid orderId, siteId;
        string hostname, provider;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT order_id,site_id,hostname,provider FROM website_ssl_orders WHERE state='queued' AND provider='acme-http01' AND (lease_until_utc IS NULL OR lease_until_utc<=UTC_TIMESTAMP(6)) ORDER BY created_utc,order_id LIMIT 1 FOR UPDATE SKIP LOCKED";
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            orderId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            hostname = reader.GetString(2);
            provider = reader.GetString(3);
        }
        var lease = Guid.NewGuid();
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_ssl_orders SET state='validating',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE),updated_utc=UTC_TIMESTAMP(6),last_error_code=NULL WHERE order_id=@id AND state='queued'";
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        update.Parameters.AddWithValue("@id", orderId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        await using var expiry = conn.CreateCommand();
        expiry.Transaction = tx;
        expiry.CommandText = "SELECT lease_until_utc FROM website_ssl_orders WHERE order_id=@id";
        expiry.Parameters.AddWithValue("@id", orderId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing SSL lease expiry.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return new(orderId, lease, siteId, hostname, provider, expires);
    }

    public async Task<AgentAcmeOrderLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        Guid orderId, siteId; Guid? subscriptionId; int storageLayoutVersion;
        string hostname, provider, documentRoot;
        int port;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT o.order_id,o.site_id,w.subscription_id,w.storage_layout_version,o.hostname,o.provider,s.document_root,j.port
FROM website_ssl_orders o
JOIN website_ssl_policies p ON p.site_id=o.site_id AND p.mode='automatic'
JOIN hosting_websites w ON w.site_id=o.site_id AND w.server_id=@server AND w.deprovisioned_utc IS NULL
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded' AND j.port=80
JOIN website_hosting_settings s ON s.site_id=w.site_id
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans plan ON plan.plan_id=sub.plan_id
WHERE o.state='queued' AND o.provider='acme-http01'
AND (w.subscription_id IS NULL OR (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6) AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND plan.enabled=1 AND plan.allow_ssl=1 AND sub.server_id=w.server_id)) AND (o.lease_until_utc IS NULL OR o.lease_until_utc<=UTC_TIMESTAMP(6))
ORDER BY o.created_utc,o.order_id
LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            orderId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            subscriptionId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2));
            storageLayoutVersion = reader.GetByte(3);
            hostname = reader.GetString(4);
            provider = reader.GetString(5);
            documentRoot = reader.GetString(6);
            port = reader.GetInt32(7);
        }
        var lease = Guid.NewGuid();
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_ssl_orders SET state='validating',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 15 MINUTE),updated_utc=UTC_TIMESTAMP(6),last_error_code=NULL WHERE order_id=@id AND state='queued'";
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        update.Parameters.AddWithValue("@id", orderId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        await using var expiry = conn.CreateCommand();
        expiry.Transaction = tx;
        expiry.CommandText = "SELECT lease_until_utc FROM website_ssl_orders WHERE order_id=@id";
        expiry.Parameters.AddWithValue("@id", orderId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing SSL lease expiry.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return new(orderId, lease, siteId, subscriptionId, storageLayoutVersion, hostname, provider, documentRoot, port, expires);
    }

    // Counts used by the production rate-limit guard. Only orders this panel created are visible; limits shared with other ACME clients are not.
    public async Task<(int IssuedLastWeek, int FailedLastHour)> RecentOrderCountsAsync(string hostname, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT COALESCE(SUM(state='issued' AND updated_utc>DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 7 DAY)),0),
COALESCE(SUM(state IN ('failed','needsAttention') AND updated_utc>DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),0)
FROM website_ssl_orders WHERE hostname=@h";
        cmd.Parameters.AddWithValue("@h", hostname);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)));
    }

    public async Task<bool> CompleteIssuedAuthenticatedAsync(AgentIdentity identity, Guid orderId, Guid leaseToken, string certificateSha256, DateTime notAfterUtc, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || orderId == Guid.Empty || leaseToken == Guid.Empty ||
            certificateSha256.Length != 64 || certificateSha256.Any(c => !char.IsAsciiHexDigit(c)) || certificateSha256 != certificateSha256.ToUpperInvariant() ||
            notAfterUtc.Kind != DateTimeKind.Utc || notAfterUtc <= DateTime.UtcNow.AddDays(1)) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_ssl_orders o
JOIN hosting_websites w ON w.site_id=o.site_id
SET o.state='issued',o.not_after_utc=@notAfter,o.certificate_sha256=@sha,o.lease_token=NULL,o.lease_until_utc=NULL,
    o.challenge_token=NULL,o.key_authorization=NULL,o.last_error_code=NULL,o.updated_utc=UTC_TIMESTAMP(6)
WHERE o.order_id=@id AND o.lease_token=@lease AND o.state IN ('validating','finalizing','installing')
  AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        update.Parameters.AddWithValue("@notAfter", notAfterUtc);
        update.Parameters.AddWithValue("@sha", certificateSha256);
        update.Parameters.AddWithValue("@id", orderId.ToString("D"));
        update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        update.Parameters.AddWithValue("@server", identity.ServerId);
        if (await update.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
    }

    public async Task<bool> FailAuthenticatedAsync(AgentIdentity identity, Guid orderId, Guid leaseToken, string errorCode, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || orderId == Guid.Empty || leaseToken == Guid.Empty ||
            string.IsNullOrWhiteSpace(errorCode) || errorCode.Length > 64 || !errorCode.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_ssl_orders o
JOIN hosting_websites w ON w.site_id=o.site_id
SET o.state='failed',o.lease_token=NULL,o.lease_until_utc=NULL,o.challenge_token=NULL,o.key_authorization=NULL,
    o.last_error_code=@error,o.updated_utc=UTC_TIMESTAMP(6)
WHERE o.order_id=@id AND o.lease_token=@lease AND o.state IN ('validating','finalizing','installing') AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        update.Parameters.AddWithValue("@error", errorCode);
        update.Parameters.AddWithValue("@id", orderId.ToString("D"));
        update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        update.Parameters.AddWithValue("@server", identity.ServerId);
        if (await update.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
    }

    public async Task<bool> SaveChallengeAsync(Guid orderId, Guid leaseToken, string orderUrl, string challengeToken, string keyAuthorization, CancellationToken token = default)
    {
        if (orderId == Guid.Empty || leaseToken == Guid.Empty || string.IsNullOrWhiteSpace(orderUrl) || orderUrl.Length > 1024 ||
            string.IsNullOrWhiteSpace(challengeToken) || challengeToken.Length > 256 || challengeToken.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(keyAuthorization) || keyAuthorization.Length > 1024 || keyAuthorization.Any(char.IsControl))
            throw new ArgumentException("Invalid ACME challenge.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE website_ssl_orders SET acme_order_url=@url,challenge_token=@challenge,key_authorization=@auth,updated_utc=UTC_TIMESTAMP(6) WHERE order_id=@id AND state='validating' AND lease_token=@lease AND lease_until_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@url", orderUrl);
        cmd.Parameters.AddWithValue("@challenge", challengeToken);
        cmd.Parameters.AddWithValue("@auth", keyAuthorization);
        cmd.Parameters.AddWithValue("@id", orderId.ToString("D"));
        cmd.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    public async Task<bool> FailOrderAsync(Guid orderId, Guid leaseToken, string errorCode, CancellationToken token = default)
    {
        if (orderId == Guid.Empty || leaseToken == Guid.Empty || string.IsNullOrWhiteSpace(errorCode) || errorCode.Length > 64 ||
            !errorCode.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) throw new ArgumentException("Invalid ACME failure.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE website_ssl_orders SET state='failed',lease_token=NULL,lease_until_utc=NULL,challenge_token=NULL,key_authorization=NULL,last_error_code=@error,updated_utc=UTC_TIMESTAMP(6) WHERE order_id=@id AND lease_token=@lease AND state IN ('validating','finalizing','installing') AND lease_until_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@error", errorCode);
        cmd.Parameters.AddWithValue("@id", orderId.ToString("D"));
        cmd.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    // Internal scheduler: it creates renewal requests only. Certificate issuance,
    // challenge validation and installation are intentionally separate workers.
    public async Task<int> ScheduleRenewalsAsync(CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT p.site_id,d.hostname
FROM website_ssl_policies p
JOIN hosting_websites w ON w.site_id=p.site_id
JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
WHERE p.mode='automatic'
AND w.deprovisioned_utc IS NULL
AND EXISTS (SELECT 1 FROM provisioning_jobs j WHERE j.job_id=w.create_job_id AND j.state='succeeded' AND j.port=80)
AND NOT EXISTS (
 SELECT 1 FROM website_ssl_orders a WHERE (a.hostname=d.hostname OR a.site_id=p.site_id) AND a.state IN ('queued','validating','finalizing','installing','needsAttention')
)
AND (
 NOT EXISTS (SELECT 1 FROM website_ssl_orders i WHERE i.site_id=p.site_id AND i.state='issued')
 OR COALESCE((SELECT MAX(i.not_after_utc) FROM website_ssl_orders i WHERE i.site_id=p.site_id AND i.state='issued'),UTC_TIMESTAMP(6))
    <= DATE_ADD(UTC_TIMESTAMP(6),INTERVAL p.renew_before_days DAY)
)
ORDER BY p.site_id
LIMIT 100
FOR UPDATE";
        var candidates = new List<(Guid SiteId,string Host)>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) candidates.Add((Guid.Parse(reader.GetString(0)),reader.GetString(1)));
        var count = 0;
        foreach (var candidate in candidates)
        {
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO website_ssl_orders (order_id,site_id,hostname,provider,state,created_utc,updated_utc) VALUES (@id,@site,@host,'acme-http01','queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("@site", candidate.SiteId.ToString("D"));
            insert.Parameters.AddWithValue("@host", candidate.Host.ToLowerInvariant());
            try { count += await insert.ExecuteNonQueryAsync(token); }
            catch (MySqlException ex) when (ex.Number == 1062) { }
        }
        await tx.CommitAsync(token);
        return count;
    }

    internal static async Task<bool> SiteExistsAsync(MySqlConnection conn, MySqlTransaction tx, string tenantId, Guid siteId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT site_id FROM hosting_websites WHERE site_id=@site AND tenant_id=@tenant FOR UPDATE";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, string tenantId, CancellationToken token)
    {
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        account.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var role = await account.ExecuteScalarAsync(token) as string;
        if (role is not ("Admin" or "Reseller" or "Customer")) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@account", accountId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return false;
        if (role == "Admin") return true;
        await using var membership = conn.CreateCommand();
        membership.Transaction = tx;
        membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@account AND tenant_id=@tenant FOR UPDATE";
        membership.Parameters.AddWithValue("@account", accountId.ToString("D"));
        membership.Parameters.AddWithValue("@tenant", tenantId);
        return await membership.ExecuteScalarAsync(token) is not null;
    }
}
