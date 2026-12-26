using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record SslUploadTarget(string Hostname);
public sealed record AgentSslUploadLease(Guid OrderId, Guid LeaseToken, Guid SiteId, string Hostname, string PfxBase64, string PfxPassword, DateTime ExpiresUtc);

// Customer-uploaded certificates. The panel validates and normalizes the bundle before it gets here; this store seals it (AES-GCM),
// queues a provider='upload' order, and hands it once to the authenticated Agent, deleting the sealed copy on claim.
public sealed class MariaDbSslUploadStore(string connectionString, SslUploadProtector protector)
{
    public static readonly TimeSpan PendingTtl = TimeSpan.FromHours(1);

    public async Task<SslUploadTarget?> GetTargetAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!MariaDbAutomaticSslStore.ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAutomaticSslStore.AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        var host = await PrimaryHostAsync(conn, tx, tenantId, siteId, token) ?? throw new KeyNotFoundException();
        return new(host);
    }

    // Conflict: policy is automatic, or an order for this site/hostname is already in flight.
    public async Task<(AccountStateResult Result, Guid? OrderId)> QueueAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, string expectedHostname,
        byte[] pfx, string password, CancellationToken token = default)
    {
        if (!MariaDbAutomaticSslStore.ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAutomaticSslStore.AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return (AccountStateResult.Forbidden, null);
        if (!await MariaDbAutomaticSslStore.SiteExistsAsync(conn, tx, tenantId, siteId, token)) return (AccountStateResult.NotFound, null);
        var host = await PrimaryHostAsync(conn, tx, tenantId, siteId, token);
        if (host is null) return (AccountStateResult.NotFound, null);
        if (!string.Equals(host, expectedHostname, StringComparison.OrdinalIgnoreCase)) return (AccountStateResult.Conflict, null);
        await ExpireAsync(conn, tx, token);

        await using (var ensure = conn.CreateCommand())
        {
            // Sites created after migration 017 have no policy row yet; that means "off".
            ensure.Transaction = tx;
            ensure.CommandText = "INSERT IGNORE INTO website_ssl_policies (site_id,mode,provider,renew_before_days,updated_utc) VALUES (@site,'off','acme-http01',30,UTC_TIMESTAMP(6))";
            ensure.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await ensure.ExecuteNonQueryAsync(token);
        }
        await using (var policy = conn.CreateCommand())
        {
            policy.Transaction = tx;
            policy.CommandText = "SELECT mode FROM website_ssl_policies WHERE site_id=@site FOR UPDATE";
            policy.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (await policy.ExecuteScalarAsync(token) as string != "off") return (AccountStateResult.Conflict, null);
        }
        await using (var active = conn.CreateCommand())
        {
            active.Transaction = tx;
            active.CommandText = "SELECT 1 FROM website_ssl_orders WHERE (site_id=@site OR hostname=@host) AND state IN ('queued','validating','finalizing','installing','needsAttention') LIMIT 1 FOR UPDATE";
            active.Parameters.AddWithValue("@site", siteId.ToString("D"));
            active.Parameters.AddWithValue("@host", host.ToLowerInvariant());
            if (await active.ExecuteScalarAsync(token) is not null) return (AccountStateResult.Conflict, null);
        }

        var orderId = Guid.NewGuid();
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO website_ssl_orders (order_id,site_id,hostname,provider,state,created_utc,updated_utc) VALUES (@id,@site,@host,'upload','queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", orderId.ToString("D"));
            insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
            insert.Parameters.AddWithValue("@host", host.ToLowerInvariant());
            try { await insert.ExecuteNonQueryAsync(token); }
            catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, null); }
        }
        var sealedSecret = protector.Seal(orderId, pfx, password);
        await using (var secret = conn.CreateCommand())
        {
            secret.Transaction = tx;
            secret.CommandText = "INSERT INTO ssl_upload_secrets (order_id,key_version,sealed_secret,created_utc) VALUES (@id,@version,@secret,UTC_TIMESTAMP(6))";
            secret.Parameters.AddWithValue("@id", orderId.ToString("D"));
            secret.Parameters.AddWithValue("@version", (int)protector.KeyVersion);
            secret.Parameters.AddWithValue("@secret", sealedSecret);
            await secret.ExecuteNonQueryAsync(token);
        }
        await using (var audit = conn.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'ssl.upload.queue',@site,'success',@correlation)";
            audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
            audit.Parameters.AddWithValue("@site", siteId.ToString("D"));
            audit.Parameters.AddWithValue("@correlation", orderId.ToString("D"));
            await audit.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, orderId);
    }

    // Cancels a pending (unclaimed) upload and removes its sealed secret.
    public async Task<AccountStateResult> CancelAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!MariaDbAutomaticSslStore.ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAutomaticSslStore.AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return AccountStateResult.Forbidden;
        if (!await MariaDbAutomaticSslStore.SiteExistsAsync(conn, tx, tenantId, siteId, token)) return AccountStateResult.NotFound;
        await using var cancel = conn.CreateCommand();
        cancel.Transaction = tx;
        cancel.CommandText = "UPDATE website_ssl_orders SET state='cancelled',updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site AND provider='upload' AND state='queued'";
        cancel.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var changed = await cancel.ExecuteNonQueryAsync(token);
        await PurgeSecretsAsync(conn, tx, token);
        await tx.CommitAsync(token);
        return changed > 0 ? AccountStateResult.Success : AccountStateResult.Conflict;
    }

    // The Agent claims one queued upload on its own server. The sealed secret is deleted in the same transaction: a claimed job is never replayed.
    public async Task<AgentSslUploadLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        await ExpireAsync(conn, tx, token);
        Guid orderId, siteId;
        string hostname;
        byte[] sealedSecret;
        ushort version;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT o.order_id,o.site_id,o.hostname,u.key_version,u.sealed_secret
FROM website_ssl_orders o
JOIN ssl_upload_secrets u ON u.order_id=o.order_id
JOIN website_ssl_policies p ON p.site_id=o.site_id AND p.mode='off'
JOIN hosting_websites w ON w.site_id=o.site_id AND w.server_id=@server AND w.deprovisioned_utc IS NULL
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
WHERE o.state='queued' AND o.provider='upload'
ORDER BY o.created_utc,o.order_id
LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
            {
                await reader.CloseAsync();
                await tx.CommitAsync(token); // keep the expiry/purge done above
                return null;
            }
            orderId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            hostname = reader.GetString(2);
            version = (ushort)reader.GetInt32(3);
            sealedSecret = (byte[])reader.GetValue(4);
        }
        var lease = Guid.NewGuid();
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE website_ssl_orders SET state='validating',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 15 MINUTE),updated_utc=UTC_TIMESTAMP(6),last_error_code=NULL WHERE order_id=@id AND state='queued'";
            update.Parameters.AddWithValue("@lease", lease.ToString("D"));
            update.Parameters.AddWithValue("@id", orderId.ToString("D"));
            if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await using (var delete = conn.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM ssl_upload_secrets WHERE order_id=@id";
            delete.Parameters.AddWithValue("@id", orderId.ToString("D"));
            await delete.ExecuteNonQueryAsync(token);
        }
        DateTime expires;
        await using (var expiry = conn.CreateCommand())
        {
            expiry.Transaction = tx;
            expiry.CommandText = "SELECT lease_until_utc FROM website_ssl_orders WHERE order_id=@id";
            expiry.Parameters.AddWithValue("@id", orderId.ToString("D"));
            expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing lease expiry.")), DateTimeKind.Utc);
        }
        var (pfx, password) = protector.Open(orderId, sealedSecret, version);
        await tx.CommitAsync(token);
        return new(orderId, lease, siteId, hostname, Convert.ToBase64String(pfx), password, expires);
    }

    private static async Task<string?> PrimaryHostAsync(MySqlConnection conn, MySqlTransaction tx, string tenantId, Guid siteId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT d.hostname FROM hosting_websites w
JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
WHERE w.site_id=@site AND w.tenant_id=@tenant AND w.deprovisioned_utc IS NULL";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    // Unclaimed uploads expire after PendingTtl: the order fails and the sealed secret is deleted.
    private static async Task ExpireAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken token)
    {
        await using var expire = conn.CreateCommand();
        expire.Transaction = tx;
        expire.CommandText = "UPDATE website_ssl_orders SET state='failed',last_error_code='upload-expired',updated_utc=UTC_TIMESTAMP(6) WHERE provider='upload' AND state='queued' AND created_utc<DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)";
        await expire.ExecuteNonQueryAsync(token);
        await PurgeSecretsAsync(conn, tx, token);
    }

    private static async Task PurgeSecretsAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken token)
    {
        await using var purge = conn.CreateCommand();
        purge.Transaction = tx;
        purge.CommandText = "DELETE u FROM ssl_upload_secrets u JOIN website_ssl_orders o ON o.order_id=u.order_id WHERE o.state<>'queued'";
        await purge.ExecuteNonQueryAsync(token);
    }
}
