using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ServiceCommandSummary(Guid CommandId, string ServerId, string Service, string Action, string State, string? ResultState, string? ErrorCode, string? Reason, DateTime CreatedUtc, DateTime? FinishedUtc);
public sealed record ServiceCommandLease(Guid CommandId, Guid LeaseToken, string Service, string Action, DateTime ExpiresUtc);

// Start/stop/restart of allow-listed Windows services. The API validates against ServerServiceCatalog and queues;
// only the Agent of the same server can claim and complete a command. Every step is written to the audit log.
public sealed class MariaDbServerServiceStore(string connectionString)
{
    public async Task<(AccountStateResult Result, Guid CommandId)> QueueAsync(Guid actor, Guid session, string serverId, string service, string action, string? reason, CancellationToken token = default)
    {
        if (!ValidId(serverId) || !ServerServiceCatalog.IsAllowedAction(service, action) || (reason is not null && (reason.Length > 200 || reason.Any(char.IsControl))))
            throw new ArgumentException("Invalid service command.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbWindowsServerStore.AuthorizeAsync(conn, tx, actor, session, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        await using (var server = conn.CreateCommand())
        {
            server.Transaction = tx;
            server.CommandText = "SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' AND enabled=1 FOR UPDATE";
            server.Parameters.AddWithValue("@server", serverId);
            if (await server.ExecuteScalarAsync(token) is null) return (AccountStateResult.NotFound, Guid.Empty);
        }
        await using (var busy = conn.CreateCommand())
        {
            busy.Transaction = tx;
            busy.CommandText = "SELECT COUNT(*) FROM server_service_commands WHERE server_id=@server AND state IN ('queued','leased') AND (state='queued' OR lease_until_utc>UTC_TIMESTAMP(6))";
            busy.Parameters.AddWithValue("@server", serverId);
            if (Convert.ToInt64(await busy.ExecuteScalarAsync(token)) > 0) return (AccountStateResult.Conflict, Guid.Empty);
        }
        var id = Guid.NewGuid();
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO server_service_commands(command_id,server_id,service_name,action_name,requested_by,reason,state,created_utc) VALUES(@id,@server,@service,@action,@actor,@reason,'queued',UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", id.ToString("D")); insert.Parameters.AddWithValue("@server", serverId);
            insert.Parameters.AddWithValue("@service", service); insert.Parameters.AddWithValue("@action", action);
            insert.Parameters.AddWithValue("@actor", actor.ToString("D")); insert.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn, tx, actor.ToString("D"), "server.service." + action + "." + service, serverId, id, "queued", token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<IReadOnlyList<ServiceCommandSummary>?> ListAsync(Guid actor, Guid session, string serverId, CancellationToken token = default)
    {
        if (!ValidId(serverId)) throw new ArgumentException("Invalid server.");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbWindowsServerStore.AuthorizeAsync(conn, tx, actor, session, token)) return null;
        await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT command_id,server_id,service_name,action_name,state,result_state,error_code,reason,created_utc,finished_utc FROM server_service_commands WHERE server_id=@server ORDER BY created_utc DESC,command_id DESC LIMIT 30";
        cmd.Parameters.AddWithValue("@server", serverId);
        var result = new List<ServiceCommandSummary>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token))
                result.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7),
                    DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc), r.IsDBNull(9) ? null : DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<ServiceCommandLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        string id, service, action;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT command_id,service_name,action_name FROM server_service_commands
WHERE server_id=@server AND state='queued' AND created_utc>DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE)
ORDER BY created_utc,command_id LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            await using var r = await select.ExecuteReaderAsync(token);
            if (!await r.ReadAsync(token)) return null;
            id = r.GetString(0); service = r.GetString(1); action = r.GetString(2);
        }
        if (!ServerServiceCatalog.IsAllowedAction(service, action)) return null;
        var lease = Guid.NewGuid();
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE server_service_commands SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 3 MINUTE) WHERE command_id=@id AND state='queued'";
            update.Parameters.AddWithValue("@lease", lease.ToString("D")); update.Parameters.AddWithValue("@id", id);
            if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await using var expiry = conn.CreateCommand(); expiry.Transaction = tx;
        expiry.CommandText = "SELECT lease_until_utc FROM server_service_commands WHERE command_id=@id";
        expiry.Parameters.AddWithValue("@id", id);
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing lease.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return new(Guid.Parse(id), lease, service, action, expires);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity, Guid commandId, Guid leaseToken, bool success, string? resultState, string? errorCode, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || commandId == Guid.Empty || leaseToken == Guid.Empty ||
            (resultState is not null && !ValidToken(resultState, 24)) || (errorCode is not null && !ValidToken(errorCode, 80))) return false;
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = @"UPDATE server_service_commands SET state=@state,result_state=@result,error_code=@error,lease_token=NULL,lease_until_utc=NULL,finished_utc=UTC_TIMESTAMP(6)
WHERE command_id=@id AND server_id=@server AND state='leased' AND lease_token=@lease AND lease_until_utc>UTC_TIMESTAMP(6)";
            update.Parameters.AddWithValue("@state", success ? "succeeded" : "failed");
            update.Parameters.AddWithValue("@result", (object?)resultState ?? DBNull.Value); update.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
            update.Parameters.AddWithValue("@id", commandId.ToString("D")); update.Parameters.AddWithValue("@server", identity.ServerId); update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
            if (await update.ExecuteNonQueryAsync(token) != 1) return false;
        }
        await AuditAsync(conn, tx, identity.ServerId, "server.service.complete", commandId.ToString("D"), commandId, success ? "success" : "failure", token);
        await tx.CommitAsync(token);
        return true;
    }

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, string actor, string action, string target, Guid correlation, string outcome, CancellationToken token)
    {
        await using var a = conn.CreateCommand(); a.Transaction = tx;
        a.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@actor,@action,@target,@outcome,@c)";
        a.Parameters.AddWithValue("@e", Guid.NewGuid().ToString("D")); a.Parameters.AddWithValue("@actor", actor); a.Parameters.AddWithValue("@action", action);
        a.Parameters.AddWithValue("@target", target); a.Parameters.AddWithValue("@outcome", outcome == "success" || outcome == "queued" ? "success" : "failure"); a.Parameters.AddWithValue("@c", correlation.ToString("D"));
        await a.ExecuteNonQueryAsync(token);
    }
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidToken(string value, int max) => value.Length is > 0 && value.Length <= max && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
