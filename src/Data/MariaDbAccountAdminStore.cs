using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record AccountSummary(Guid AccountId, string Username, string Role, bool Enabled, DateTime CreatedUtc);
public enum AccountStateResult { Success, Forbidden, NotFound, Conflict }

// Account administration: authorization is checked against locked database rows,
// not a role supplied by the client or embedded in a token.
public sealed class MariaDbAccountAdminStore(string connectionString)
{
    public async Task<IReadOnlyList<AccountSummary>?> ListAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT account_id,username,role_name,enabled,created_utc FROM panel_accounts ORDER BY username LIMIT 200";
        var result = new List<AccountSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3), DateTime.SpecifyKind(rows.GetDateTime(4), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AccountStateResult> SetEnabledAsync(Guid actorId, Guid sessionId, Guid targetId, bool enabled, CancellationToken token = default)
    {
        if (targetId == Guid.Empty) return AccountStateResult.NotFound;
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        // Lock administrators in stable order before changing account state.
        await using (var admins = conn.CreateCommand())
        {
            admins.Transaction = tx;
            admins.CommandText = "SELECT account_id FROM panel_accounts WHERE role_name='Admin' ORDER BY account_id FOR UPDATE";
            await using var rows = await admins.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) { }
        }
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        if (!enabled && actorId == targetId) return AccountStateResult.Conflict;
        await using var target = conn.CreateCommand();
        target.Transaction = tx;
        target.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@target FOR UPDATE";
        target.Parameters.AddWithValue("@target", targetId.ToString("D"));
        var role = await target.ExecuteScalarAsync(token) as string;
        if (role is null) return AccountStateResult.NotFound;
        // The authorized, enabled actor remains an administrator, so disabling
        // another account cannot remove the last enabled administrator.
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE panel_accounts SET enabled=@enabled WHERE account_id=@target";
        update.Parameters.AddWithValue("@enabled", enabled);
        update.Parameters.AddWithValue("@target", targetId.ToString("D"));
        await update.ExecuteNonQueryAsync(token);
        if (!enabled)
        {
            await using var revoke = conn.CreateCommand();
            revoke.Transaction = tx;
            revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@target AND revoked_utc IS NULL";
            revoke.Parameters.AddWithValue("@target", targetId.ToString("D"));
            await revoke.ExecuteNonQueryAsync(token);
        }
        else
        {
            await using var reset = conn.CreateCommand();
            reset.Transaction = tx;
            reset.CommandText = "DELETE FROM account_login_limits WHERE account_id=@target";
            reset.Parameters.AddWithValue("@target", targetId.ToString("D"));
            await reset.ExecuteNonQueryAsync(token);
        }
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        audit.Parameters.AddWithValue("@action", enabled ? "account.enable" : "account.disable");
        audit.Parameters.AddWithValue("@target", targetId.ToString("D"));
        audit.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
        if (actorId == Guid.Empty || sessionId == Guid.Empty) return false;
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@actor AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await session.ExecuteScalarAsync(token) is not null;
    }
}
