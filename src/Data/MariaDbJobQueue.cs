using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record QueueSiteRequest(string TenantId, string ActorId, string ServerId, string Platform, string IdempotencyKey, SiteRequest Site);
public sealed record QueueSiteResult(Guid JobId, bool Existing, string State);
public sealed record JobSummary(Guid JobId, string ServerId, string Platform, int SchemaVersion, string SiteName, string Hostname, int Port, string State, DateTime CreatedUtc, bool LeaseExpired);
public sealed class AuthorizationRevokedException() : Exception("Account is not authorized for this tenant.");
public sealed class ServerNotAssignedException() : Exception("Server is unavailable for this tenant.");
public sealed class IdempotencyConflictException() : Exception("Idempotency key is already used for a different request.");
public sealed class MariaDbJobQueue(string connectionString)
{
    internal Task<QueueSiteResult> EnqueueSiteAsync(QueueSiteRequest request, CancellationToken cancellationToken = default) => EnqueueCoreAsync(request, null, cancellationToken);
    public Task<QueueSiteResult> EnqueueAuthorizedSiteAsync(QueueSiteRequest request, Guid authenticatedAccountId, CancellationToken cancellationToken = default)
    {
        if (authenticatedAccountId == Guid.Empty || request is null || !string.Equals(request.ActorId, authenticatedAccountId.ToString("D"), StringComparison.Ordinal)) throw new AuthorizationRevokedException();
        return EnqueueCoreAsync(request, authenticatedAccountId, cancellationToken);
    }
    private async Task<QueueSiteResult> EnqueueCoreAsync(QueueSiteRequest request, Guid? authenticatedAccountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidId(request.TenantId, 128) || !ValidId(request.ActorId, 128) || !ValidId(request.ServerId, 128) || request.Platform is not ("windows" or "linux") || !ValidId(request.IdempotencyKey, 128) || request.IdempotencyKey.Length < 8 || request.Site is null || SiteValidator.Validate(request.Site).Count != 0)
            throw new ArgumentException("Invalid provisioning request.", nameof(request));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request.ActorId, request.ServerId, request.Platform, request.Site.Name, request.Site.Hostname, request.Site.Port }))));
        var jobId = Guid.NewGuid();
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (authenticatedAccountId is { } accountId) await EnsureAuthorizedAsync(connection, transaction, accountId, request.TenantId, cancellationToken);
            await EnsureServerAssignedAsync(connection, transaction, request, cancellationToken);
            await using var job = connection.CreateCommand();
            job.Transaction = transaction;
            job.CommandText = "INSERT INTO provisioning_jobs (job_id,tenant_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc) VALUES (@id,@tenant,@actor,@server,@platform,1,@key,@hash,@name,@host,@port,'queued',@created)";
            job.Parameters.AddWithValue("@id", jobId.ToString("D"));
            job.Parameters.AddWithValue("@tenant", request.TenantId);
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
            await EnsureServerAssignedAsync(connection, retry, request, cancellationToken);
            await using var lookup = connection.CreateCommand();
            lookup.Transaction = retry;
            lookup.CommandText = "SELECT job_id, request_hash, state FROM provisioning_jobs WHERE tenant_id=@tenant AND idempotency_key=@key";
            lookup.Parameters.AddWithValue("@tenant", request.TenantId);
            lookup.Parameters.AddWithValue("@key", request.IdempotencyKey);
            Guid existingId; string existingState;
            await using (var rows = await lookup.ExecuteReaderAsync(cancellationToken))
            {
                if (!await rows.ReadAsync(cancellationToken)) throw;
                if (!string.Equals(rows.GetString(1), fingerprint, StringComparison.Ordinal)) throw new IdempotencyConflictException();
                existingId = rows.GetGuid(0); existingState = rows.GetString(2);
            }
            await retry.CommitAsync(cancellationToken);
            return new(existingId, true, existingState);
        }
    }
    public async Task<IReadOnlyList<JobSummary>> GetRecentAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (!ValidId(tenantId, 128)) throw new ArgumentException("Invalid tenant ID.", nameof(tenantId));
        await using var connection = new MySqlConnection(connectionString);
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
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_id,server_id,platform,schema_version,site_name,hostname,port,state,created_utc,CASE WHEN state='leased' AND (lease_until_utc IS NULL OR lease_until_utc <= UTC_TIMESTAMP(6)) THEN 1 ELSE 0 END AS lease_expired FROM provisioning_jobs WHERE tenant_id=@tenant AND job_id=@job LIMIT 1";
        command.Parameters.AddWithValue("@tenant", tenantId);
        command.Parameters.AddWithValue("@job", jobId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetString(7), DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.GetBoolean(9));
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
