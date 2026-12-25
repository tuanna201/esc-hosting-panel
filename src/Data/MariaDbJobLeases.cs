using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record JobLease(Guid JobId, Guid LeaseToken, string TenantId, string ServerId, string Platform, Guid? SubscriptionId, int StorageLayoutVersion, int? DiskQuotaMb, SiteRequest Site, DateTime ExpiresUtc);
// This internal queue layer has no agent transport; caller must authenticate and bind server identity via mTLS.
public sealed class MariaDbJobLeases(string connectionString)
{
    public Task<JobLease?> TryClaimAsync(string serverId, string platform, CancellationToken token = default)
        => TryClaimCoreAsync(serverId, platform, null, token);
    public Task<JobLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
        => identity.Platform == "windows" && !string.IsNullOrEmpty(identity.CertificateSha256)
            ? TryClaimCoreAsync(identity.ServerId, identity.Platform, identity.CertificateSha256, token)
            : Task.FromResult<JobLease?>(null);
    private async Task<JobLease?> TryClaimCoreAsync(string serverId, string platform, string? pin, CancellationToken token)
    {
        if (!ValidId(serverId) || platform != "windows") throw new ArgumentException("Invalid server identity.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (pin is not null && !await MariaDbAgentStore.LockIdentityAsync(conn, tx, serverId, pin, token)) return null;
        await using var select = conn.CreateCommand();
        select.Transaction = tx;
        select.CommandText = @"SELECT j.job_id,j.tenant_id,j.subscription_id,COALESCE(w.storage_layout_version,1),p.disk_quota_mb,j.site_name,j.hostname,j.port
FROM provisioning_jobs j
JOIN hosting_servers s ON s.server_id=j.server_id AND s.platform='windows' AND s.enabled=1
LEFT JOIN hosting_websites w ON w.create_job_id=j.job_id
JOIN tenant_servers ts ON ts.tenant_id=j.tenant_id AND ts.server_id=j.server_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=j.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE j.server_id=@server AND j.platform='windows' AND j.schema_version=1 AND j.state='queued'
AND (j.subscription_id IS NULL OR (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6)
 AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=j.server_id))
ORDER BY j.created_utc,j.job_id LIMIT 1 FOR UPDATE SKIP LOCKED";
        select.Parameters.AddWithValue("@server", serverId); select.Parameters.AddWithValue("@platform", platform);
        Guid jobId; Guid? subscriptionId; int storageLayoutVersion; int? diskQuotaMb; string tenant, name, hostname; int port;
        await using (var reader = await select.ExecuteReaderAsync(token)) {
            if (!await reader.ReadAsync(token)) return null;
            jobId = reader.GetGuid(0); tenant = reader.GetString(1); subscriptionId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)); storageLayoutVersion = reader.GetByte(3); diskQuotaMb = reader.IsDBNull(4) ? null : checked((int)reader.GetUInt32(4)); name = reader.GetString(5); hostname = reader.GetString(6); port = reader.GetInt32(7);
        }
        var lease = Guid.NewGuid();
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE provisioning_jobs SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6), INTERVAL 5 MINUTE),attempt=attempt+1 WHERE job_id=@id AND state='queued'";
        update.Parameters.AddWithValue("@lease", lease.ToString("D")); update.Parameters.AddWithValue("@id", jobId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Job claim was lost.");
        await AuditAsync(conn, tx, serverId, "job.claim", jobId, "success", token);
        await using var expiry = conn.CreateCommand();
        expiry.Transaction = tx; expiry.CommandText = "SELECT lease_until_utc FROM provisioning_jobs WHERE job_id=@id"; expiry.Parameters.AddWithValue("@id", jobId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing lease expiry.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return new(jobId, lease, tenant, serverId, platform, subscriptionId, storageLayoutVersion, diskQuotaMb, new SiteRequest(name, hostname, port), expires);
    }
    public Task<bool> CompleteAsync(string serverId, Guid jobId, Guid leaseToken, bool verifiedSuccess, CancellationToken token = default)
        => CompleteCoreAsync(serverId, jobId, leaseToken, verifiedSuccess, null, token);
    public Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity, Guid jobId, Guid leaseToken, bool verifiedSuccess, CancellationToken token = default)
        => identity.Platform == "windows" && !string.IsNullOrEmpty(identity.CertificateSha256)
            ? CompleteCoreAsync(identity.ServerId, jobId, leaseToken, verifiedSuccess, identity.CertificateSha256, token)
            : Task.FromResult(false);
    private async Task<bool> CompleteCoreAsync(string serverId, Guid jobId, Guid leaseToken, bool verifiedSuccess, string? pin, CancellationToken token)
    {
        if (!ValidId(serverId) || jobId == Guid.Empty || leaseToken == Guid.Empty) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (pin is not null && !await MariaDbAgentStore.LockIdentityAsync(conn, tx, serverId, pin, token)) return false;

        bool subscriptionAllowsSuccess=true;
        await using(var state=conn.CreateCommand())
        {
            state.Transaction=tx;
            state.CommandText=@"SELECT CASE WHEN j.subscription_id IS NULL THEN 1
WHEN sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6)
 AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=j.server_id THEN 1 ELSE 0 END
FROM provisioning_jobs j
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=j.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE j.job_id=@id AND j.server_id=@server AND j.state='leased' AND j.lease_token=@lease
AND j.lease_until_utc>UTC_TIMESTAMP(6) FOR UPDATE";
            state.Parameters.AddWithValue("@id",jobId.ToString("D"));state.Parameters.AddWithValue("@server",serverId);state.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));
            var allowed=await state.ExecuteScalarAsync(token);
            if(allowed is null)return false;
            subscriptionAllowsSuccess=Convert.ToInt32(allowed)==1;
        }
        var acceptedSuccess=verifiedSuccess&&subscriptionAllowsSuccess;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE provisioning_jobs j SET j.state=@state,j.lease_token=NULL,j.lease_until_utc=NULL WHERE j.job_id=@id AND j.server_id=@server AND j.state='leased' AND j.lease_token=@lease AND j.lease_until_utc > UTC_TIMESTAMP(6) AND (@verified=0 OR EXISTS (SELECT 1 FROM hosting_servers s JOIN tenant_servers ts ON ts.server_id=s.server_id AND ts.tenant_id=j.tenant_id WHERE s.server_id=j.server_id AND s.platform=j.platform AND s.enabled=1))";
        update.Parameters.AddWithValue("@state", acceptedSuccess ? "succeeded" : "needsAttention");
        update.Parameters.AddWithValue("@verified", acceptedSuccess ? 1 : 0);
        update.Parameters.AddWithValue("@id", jobId.ToString("D")); update.Parameters.AddWithValue("@server", serverId); update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return false;
        await AuditAsync(conn, tx, serverId, "job.complete", jobId, acceptedSuccess ? "success" : "failure", token);
        await tx.CommitAsync(token);
        return true;
    }
    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, string server, string action, Guid id, string outcome, CancellationToken token)
    {
        await using var command = conn.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,@action,@target,@outcome,@correlation)";
        command.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D")); command.Parameters.AddWithValue("@actor", server); command.Parameters.AddWithValue("@action", action); command.Parameters.AddWithValue("@target", id.ToString("D")); command.Parameters.AddWithValue("@outcome", outcome); command.Parameters.AddWithValue("@correlation", id.ToString("D"));
        await command.ExecuteNonQueryAsync(token);
    }
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
