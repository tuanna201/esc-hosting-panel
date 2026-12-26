using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record QueueSiteRequest(string TenantId, string ActorId, string ServerId, string Platform, string IdempotencyKey, SiteRequest Site, Guid? SubscriptionId = null);
public sealed record QueueSiteResult(Guid JobId, bool Existing, string State);
public sealed record JobSummary(Guid JobId, string ServerId, string Platform, int SchemaVersion, string SiteName, string Hostname, int Port, string State, DateTime CreatedUtc, bool LeaseExpired);
public sealed class AuthorizationRevokedException() : Exception("Account is not authorized for this tenant.");
public sealed class ServerNotAssignedException() : Exception("Server is unavailable for this tenant.");
public sealed class WebsiteConflictException() : Exception("Website name or hostname already reserved.");
public sealed class IdempotencyConflictException() : Exception("Idempotency key is already used for a different request.");
public sealed class SubscriptionUnavailableException() : Exception("Hosting subscription is unavailable.");
public class SubscriptionQuotaExceededException() : Exception("Hosting subscription quota is exceeded.");
public sealed class ResellerPlanQuotaExceededException : SubscriptionQuotaExceededException { }
public sealed class SubscriptionServerConflictException() : Exception("Hosting subscription is already bound to another Windows server.");
public sealed class SubscriptionStorageMigrationRequiredException() : Exception("Hosting subscription contains legacy storage that must be migrated before new allocations.");
public sealed class FtpPortUnavailableException() : Exception("No FTPS port is available on the selected server.");
public sealed class MariaDbJobQueue(string connectionString)
{
    internal Task<QueueSiteResult> EnqueueSiteAsync(QueueSiteRequest request, CancellationToken cancellationToken = default) => EnqueueCoreAsync(request, null, cancellationToken);
    public Task<QueueSiteResult> EnqueueAuthorizedSiteAsync(QueueSiteRequest request, Guid authenticatedAccountId, CancellationToken cancellationToken = default)
    {
        if (authenticatedAccountId == Guid.Empty || request is null || !string.Equals(request.ActorId, authenticatedAccountId.ToString("D"), StringComparison.Ordinal)) throw new AuthorizationRevokedException();
        return EnqueueCoreAsync(request, authenticatedAccountId, cancellationToken);
    }
    public Task<QueueSiteResult> EnqueueWebsiteAsync(QueueSiteRequest request, Guid accountId, Guid sessionId, CancellationToken token = default)
    {
        if (request is null || accountId == Guid.Empty || sessionId == Guid.Empty || request.ActorId != accountId.ToString("D") || request.Platform != "windows") throw new AuthorizationRevokedException();
        return EnqueueCoreAsync(request, accountId, token, sessionId);
    }
    public Task<QueueSiteResult> EnqueueMemberWebsiteAsync(QueueSiteRequest request, CancellationToken token = default)
    {
        if (request is null || request.ActorId != "member.esc.vn" || request.Platform != "windows" || request.SubscriptionId is null || request.SubscriptionId == Guid.Empty)
            throw new AuthorizationRevokedException();
        return EnqueueCoreAsync(request, null, token, null, trustedExternalWebsite: true);
    }
    public Task<QueueSiteResult> EnqueuePartnerWebsiteAsync(QueueSiteRequest request, CancellationToken token = default)
    {
        if (request is null || !request.ActorId.StartsWith("partner-", StringComparison.Ordinal) || request.ActorId.Length > 128 ||
            request.Platform != "windows" || request.SubscriptionId is null || request.SubscriptionId == Guid.Empty)
            throw new AuthorizationRevokedException();
        return EnqueueCoreAsync(request, null, token, null, trustedExternalWebsite: true);
    }
    private async Task<QueueSiteResult> EnqueueCoreAsync(QueueSiteRequest request, Guid? authenticatedAccountId, CancellationToken cancellationToken, Guid? websiteSession = null, bool trustedExternalWebsite = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        // No server given: let the panel place the website (sole server, or least loaded assigned one).
        if (string.IsNullOrWhiteSpace(request.ServerId) && (websiteSession.HasValue || trustedExternalWebsite)) request = request with { ServerId = "auto" };
        if (!ValidId(request.TenantId, 128) || !ValidId(request.ActorId, 128) || !ValidId(request.ServerId, 128) || request.Platform != "windows" || !ValidId(request.IdempotencyKey, 128) || request.IdempotencyKey.Length < 8 || request.Site is null || SiteValidator.Validate(request.Site).Count != 0)
            throw new ArgumentException("Invalid provisioning request.", nameof(request));
        var autoSelect=request.ServerId=="auto" && (websiteSession.HasValue || trustedExternalWebsite);
        if(request.ServerId=="auto"&&!autoSelect)throw new ArgumentException("Automatic placement requires a website subscription.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request.ActorId, request.ServerId, request.Platform, request.SubscriptionId, request.Site.Name, request.Site.Hostname, request.Site.Port }))));
        var jobId = Guid.NewGuid();
        await using var connection = MariaDbConnections.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (authenticatedAccountId is { } accountId) await EnsureAuthorizedAsync(connection, transaction, accountId, request.TenantId, cancellationToken);
            if (websiteSession is { } sid) await EnsureSessionAsync(connection, transaction, authenticatedAccountId!.Value, sid, cancellationToken);
            // Serialize reservations and idempotency within a tenant before selecting a host.
            if(websiteSession.HasValue || trustedExternalWebsite)
            {
                await using var tenantLock=connection.CreateCommand();
                tenantLock.Transaction=transaction;
                tenantLock.CommandText="SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";
                tenantLock.Parameters.AddWithValue("@tenant",request.TenantId);
                if(await tenantLock.ExecuteScalarAsync(cancellationToken)is null)throw new AuthorizationRevokedException();
                await using var existing=connection.CreateCommand();
                existing.Transaction=transaction;
                existing.CommandText=@"SELECT j.job_id,j.request_hash,j.state,w.site_id
FROM provisioning_jobs j LEFT JOIN hosting_websites w ON w.create_job_id=j.job_id AND w.tenant_id=j.tenant_id
WHERE j.tenant_id=@tenant AND j.idempotency_key=@key FOR UPDATE";
                existing.Parameters.AddWithValue("@tenant",request.TenantId);
                existing.Parameters.AddWithValue("@key",request.IdempotencyKey);
                QueueSiteResult? previous=null;
                await using(var rows=await existing.ExecuteReaderAsync(cancellationToken))
                    if(await rows.ReadAsync(cancellationToken))
                    {
                        if(rows.IsDBNull(3)||!string.Equals(rows.GetString(1),fingerprint,StringComparison.Ordinal))throw new IdempotencyConflictException();
                        previous=new(rows.GetGuid(0),true,rows.GetString(2));
                    }
                if(previous is not null){await transaction.CommitAsync(cancellationToken);return previous;}
            }
            if(!autoSelect)await EnsureServerAssignedAsync(connection, transaction, request, cancellationToken);
            HostingQuota? quota = null;
            if (websiteSession.HasValue || trustedExternalWebsite)
            {
                if (request.SubscriptionId is null || request.SubscriptionId == Guid.Empty) throw new SubscriptionUnavailableException();
                quota = await MariaDbHostingQuota.LockSubscriptionAsync(connection, transaction, request.TenantId, request.SubscriptionId.Value, cancellationToken);
                if (quota is null) throw new SubscriptionUnavailableException();
                if (!await MariaDbHostingQuota.CanAddWebsiteAsync(connection, transaction, quota, cancellationToken)) throw new SubscriptionQuotaExceededException();
                if (!await MariaDbResellerLimits.AllowsAsync(connection, transaction, request.TenantId, ResellerResource.Websites, authenticatedAccountId, cancellationToken)) throw new ResellerPlanQuotaExceededException();
                if(autoSelect)
                {
                    var sole=await MariaDbServerPlacement.SoleServerAsync(connection,transaction,request.TenantId,cancellationToken);
                    var selected=await MariaDbServerPlacement.SelectAsync(connection,transaction,request.TenantId,quota.SubscriptionId,cancellationToken);
                    // A single-server panel may have no placement policy row; the sole server is still usable.
                    selected??=sole;
                    if(selected is null)throw new ServerNotAssignedException();
                    request=request with {ServerId=selected};
                    await EnsureServerAssignedAsync(connection,transaction,request,cancellationToken);
                }
                // The server row is already locked by EnsureServerAssignedAsync.
                // Explicit provisioning honors configured policies; legacy servers without a policy
                // continue to use the existing assignment checks.
                if (!await MariaDbServerPlacement.EligibleAsync(connection, transaction, request.ServerId, false, cancellationToken))
                    throw new ServerNotAssignedException();
                await BindSubscriptionServerAsync(connection, transaction, quota.SubscriptionId, request.ServerId, cancellationToken);
            }
            await using var job = connection.CreateCommand();
            job.Transaction = transaction;
            job.CommandText = "INSERT INTO provisioning_jobs (job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc) VALUES (@id,@tenant,@subscription,@actor,@server,@platform,1,@key,@hash,@name,@host,@port,'queued',@created)";
            job.Parameters.AddWithValue("@id", jobId.ToString("D"));
            job.Parameters.AddWithValue("@tenant", request.TenantId);
            job.Parameters.AddWithValue("@subscription",(object?)request.SubscriptionId?.ToString("D")??DBNull.Value);
            job.Parameters.AddWithValue("@actor", request.ActorId);
            job.Parameters.AddWithValue("@server", request.ServerId);
            job.Parameters.AddWithValue("@platform", request.Platform);
            job.Parameters.AddWithValue("@key", request.IdempotencyKey);
            job.Parameters.AddWithValue("@hash", fingerprint);
            job.Parameters.AddWithValue("@name", request.Site.Name);
            job.Parameters.AddWithValue("@host", request.Site.Hostname);
            job.Parameters.AddWithValue("@port", request.Site.Port);
            job.Parameters.AddWithValue("@created", DateTime.UtcNow);
            await job.ExecuteNonQueryAsync(cancellationToken);
            if (websiteSession.HasValue || trustedExternalWebsite) await ReserveWebsiteAsync(connection, transaction, request, jobId, quota!, cancellationToken);
            await using var audit = connection.CreateCommand();
            audit.Transaction = transaction;
            audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,@time,@actor,'site.create.requested',@target,'success',@correlation)";
            audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@time", DateTime.UtcNow);
            audit.Parameters.AddWithValue("@actor", request.ActorId);
            audit.Parameters.AddWithValue("@target", jobId.ToString("D"));
            audit.Parameters.AddWithValue("@correlation", jobId.ToString("D"));
            await audit.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(jobId, false, "queued");
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            await using var retry = await connection.BeginTransactionAsync(cancellationToken);
            if (authenticatedAccountId is { } accountId) await EnsureAuthorizedAsync(connection, retry, accountId, request.TenantId, cancellationToken);
            if (websiteSession is { } sid) await EnsureSessionAsync(connection, retry, authenticatedAccountId!.Value, sid, cancellationToken);
            if(!autoSelect && !websiteSession.HasValue && !trustedExternalWebsite)await EnsureServerAssignedAsync(connection, retry, request, cancellationToken);
            await using var lookup = connection.CreateCommand();
            lookup.Transaction = retry;
            lookup.CommandText = "SELECT job_id, request_hash, state FROM provisioning_jobs WHERE tenant_id=@tenant AND idempotency_key=@key";
            lookup.Parameters.AddWithValue("@tenant", request.TenantId);
            lookup.Parameters.AddWithValue("@key", request.IdempotencyKey);
            Guid existingId; string existingState;
            await using (var rows = await lookup.ExecuteReaderAsync(cancellationToken))
            {
                if (!await rows.ReadAsync(cancellationToken)) { if (websiteSession.HasValue || trustedExternalWebsite) throw new WebsiteConflictException(); throw; }
                if (!string.Equals(rows.GetString(1), fingerprint, StringComparison.Ordinal)) throw new IdempotencyConflictException();
                existingId = rows.GetGuid(0); existingState = rows.GetString(2);
            }
            if (websiteSession.HasValue || trustedExternalWebsite)
            {
                await using var check = connection.CreateCommand();
                check.Transaction = retry;
                check.CommandText = "SELECT site_id FROM hosting_websites WHERE create_job_id=@id AND tenant_id=@tenant";
                check.Parameters.AddWithValue("@id", existingId.ToString("D"));
                check.Parameters.AddWithValue("@tenant", request.TenantId);
                if (await check.ExecuteScalarAsync(cancellationToken) is null) throw new IdempotencyConflictException();
            }
            await retry.CommitAsync(cancellationToken);
            return new(existingId, true, existingState);
        }
    }
    public async Task<IReadOnlyList<JobSummary>> GetRecentAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (!ValidId(tenantId, 128)) throw new ArgumentException("Invalid tenant ID.", nameof(tenantId));
        await using var connection = MariaDbConnections.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_id,server_id,platform,schema_version,site_name,hostname,port,state,created_utc,CASE WHEN state='leased' AND (lease_until_utc IS NULL OR lease_until_utc <= UTC_TIMESTAMP(6)) THEN 1 ELSE 0 END AS lease_expired FROM provisioning_jobs WHERE tenant_id=@tenant ORDER BY created_utc DESC, job_id DESC LIMIT 100";
        command.Parameters.AddWithValue("@tenant", tenantId);
        var jobs = new List<JobSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetString(7), DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetBoolean(9)));
        return jobs;
    }
    public async Task<JobSummary?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
    {
        if (!ValidId(tenantId, 128) || jobId == Guid.Empty) throw new ArgumentException("Invalid job lookup.");
        await using var connection = MariaDbConnections.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_id,server_id,platform,schema_version,site_name,hostname,port,state,created_utc,CASE WHEN state='leased' AND (lease_until_utc IS NULL OR lease_until_utc <= UTC_TIMESTAMP(6)) THEN 1 ELSE 0 END AS lease_expired FROM provisioning_jobs WHERE tenant_id=@tenant AND job_id=@job LIMIT 1";
        command.Parameters.AddWithValue("@tenant", tenantId);
        command.Parameters.AddWithValue("@job", jobId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetString(7), DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetBoolean(9));
    }
    private static async Task EnsureSessionAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await cmd.ExecuteScalarAsync(token) is null) throw new AuthorizationRevokedException();
    }

    private static async Task ReserveWebsiteAsync(MySqlConnection conn, MySqlTransaction tx, QueueSiteRequest request, Guid jobId, HostingQuota quota, CancellationToken token)
    {
        // The job and desired website/domain are committed together. Do not treat
        // any legacy or new queued job as evidence of an actual IIS binding.
        await using var tenant = conn.CreateCommand();
        tenant.Transaction = tx;
        tenant.CommandText = "SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";
        tenant.Parameters.AddWithValue("@tenant", request.TenantId);
        if (await tenant.ExecuteScalarAsync(token) is null) throw new AuthorizationRevokedException();
        await using var site = conn.CreateCommand();
        site.Transaction = tx;
        site.CommandText = "INSERT INTO hosting_websites (site_id,tenant_id,subscription_id,storage_layout_version,server_id,site_name,create_job_id,created_utc) VALUES (@id,@tenant,@subscription,2,@server,@name,@job,UTC_TIMESTAMP(6))";
        site.Parameters.AddWithValue("@id", jobId.ToString("D"));
        site.Parameters.AddWithValue("@job", jobId.ToString("D"));
        site.Parameters.AddWithValue("@tenant", request.TenantId);
        site.Parameters.AddWithValue("@subscription", quota.SubscriptionId.ToString("D"));
        site.Parameters.AddWithValue("@server", request.ServerId);
        site.Parameters.AddWithValue("@name", request.Site.Name);
        await site.ExecuteNonQueryAsync(token);
        await using var settings = conn.CreateCommand();
        settings.Transaction = tx;
        settings.CommandText = "INSERT INTO website_hosting_settings (site_id,document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc) VALUES (@site,'.','static',NULL,@cpu,@memory,UTC_TIMESTAMP(6))";
        settings.Parameters.AddWithValue("@site", jobId.ToString("D"));
        settings.Parameters.AddWithValue("@cpu",quota.CpuLimitPercent);
        settings.Parameters.AddWithValue("@memory",quota.PrivateMemoryMb);
        await settings.ExecuteNonQueryAsync(token);
        await using var domain = conn.CreateCommand();
        domain.Transaction = tx;
        domain.CommandText = "INSERT INTO hosting_domains (domain_id,site_id,hostname,domain_kind,created_utc) VALUES (@id,@site,@hostname,'primary',UTC_TIMESTAMP(6))";
        domain.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        domain.Parameters.AddWithValue("@site", jobId.ToString("D"));
        domain.Parameters.AddWithValue("@hostname", request.Site.Hostname!.ToLowerInvariant());
        await domain.ExecuteNonQueryAsync(token);
        if (quota.MaxTransferAccountsPerSite > 0)
        {
            // Reserve the login and a unique port with the website. The server
            // row is locked for this transaction, serializing allocations.
            // FTPS stays disabled until its hostname has a valid TLS certificate.
            var used = new HashSet<int>();
            await using (var ports = conn.CreateCommand())
            {
                ports.Transaction = tx;
                ports.CommandText = @"SELECT a.listen_port FROM website_transfer_access a
JOIN hosting_websites w ON w.site_id=a.site_id
WHERE w.server_id=@server AND a.protocol='ftp' AND a.listen_port IS NOT NULL";
                ports.Parameters.AddWithValue("@server", request.ServerId);
                await using var rows = await ports.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token)) used.Add(rows.GetInt32(0));
            }
            var port = Enumerable.Range(20000, 10000).FirstOrDefault(p => !used.Contains(p));
            if (port == 0) throw new FtpPortUnavailableException();
            await using var ftp = conn.CreateCommand();
            ftp.Transaction = tx;
            ftp.CommandText = @"INSERT INTO website_transfer_access
(access_id,site_id,protocol,login_name,ssh_public_key,listen_port,enabled,created_utc,updated_utc)
VALUES (@id,@site,'ftp',@login,NULL,@port,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            ftp.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
            ftp.Parameters.AddWithValue("@site", jobId.ToString("D"));
            ftp.Parameters.AddWithValue("@login", Esc.Panel.Core.FtpAccountPolicy.DefaultLogin(jobId));
            ftp.Parameters.AddWithValue("@port", port);
            await ftp.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task EnsureAuthorizedAsync(MySqlConnection connection, MySqlTransaction transaction, Guid accountId, string tenantId, CancellationToken token)
    {
        await using var account = connection.CreateCommand(); account.Transaction = transaction;
        account.CommandText = "SELECT role_name,enabled FROM panel_accounts WHERE account_id=@id FOR UPDATE";
        account.Parameters.AddWithValue("@id", accountId.ToString("D"));
        string? role = null; bool enabled = false;
        await using (var reader = await account.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token)) { role = reader.GetString(0); enabled = reader.GetBoolean(1); }
        if (!enabled || !Enum.TryParse<PanelRole>(role, false, out var parsed) || !Enum.IsDefined(parsed) || !string.Equals(role, parsed.ToString(), StringComparison.Ordinal)) throw new AuthorizationRevokedException();
        if (parsed == PanelRole.Admin) return;
        await using var membership = connection.CreateCommand(); membership.Transaction = transaction;
        membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@id AND tenant_id=@tenant FOR UPDATE";
        membership.Parameters.AddWithValue("@id", accountId.ToString("D")); membership.Parameters.AddWithValue("@tenant", tenantId);
        var assigned = await membership.ExecuteScalarAsync(token) as string;
        var tenants = assigned is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal) { assigned };
        if (!AccessControl.CanAccess(new AccessPrincipal(accountId.ToString("D"), parsed, tenants), PanelPermission.SiteManage, tenantId)) throw new AuthorizationRevokedException();
    }
    private static async Task BindSubscriptionServerAsync(MySqlConnection conn,MySqlTransaction tx,Guid subscriptionId,string serverId,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT server_id FROM hosting_subscriptions WHERE subscription_id=@subscription FOR UPDATE";
        cmd.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
        var current=await cmd.ExecuteScalarAsync(token);
        if(current is DBNull||current is null)
        {
            await using var bind=conn.CreateCommand();bind.Transaction=tx;
            bind.CommandText="UPDATE hosting_subscriptions SET server_id=@server,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@subscription AND server_id IS NULL";
            bind.Parameters.AddWithValue("@server",serverId);bind.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            if(await bind.ExecuteNonQueryAsync(token)!=1)throw new SubscriptionUnavailableException();
            return;
        }
        if(!string.Equals((string)current,serverId,StringComparison.Ordinal))throw new SubscriptionServerConflictException();
        await using var legacy=conn.CreateCommand();legacy.Transaction=tx;
        legacy.CommandText="SELECT COUNT(*) FROM hosting_websites WHERE subscription_id=@subscription AND storage_layout_version<>2";
        legacy.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
        if(Convert.ToInt64(await legacy.ExecuteScalarAsync(token))!=0)throw new SubscriptionStorageMigrationRequiredException();
    }

    private static async Task EnsureServerAssignedAsync(MySqlConnection connection, MySqlTransaction transaction, QueueSiteRequest request, CancellationToken token)
    {
        await using var server = connection.CreateCommand(); server.Transaction = transaction;
        server.CommandText = "SELECT s.platform FROM hosting_servers s JOIN tenant_servers t ON t.server_id=s.server_id WHERE t.tenant_id=@tenant AND s.server_id=@server AND s.enabled=1 FOR UPDATE";
        server.Parameters.AddWithValue("@tenant", request.TenantId); server.Parameters.AddWithValue("@server", request.ServerId);
        var platform = await server.ExecuteScalarAsync(token) as string;
        if (!string.Equals(platform, request.Platform, StringComparison.Ordinal)) throw new ServerNotAssignedException();
    }
    private static bool ValidId(string? value, int max) => value is { Length: > 0 } && value.Length <= max && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
