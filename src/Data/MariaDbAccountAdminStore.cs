using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record AccountSummary(Guid AccountId, string Username, string Role, bool Enabled, DateTime CreatedUtc, string? ContactName = null, string? Email = null);
public enum AccountStateResult { Success, Forbidden, NotFound, Conflict }

// Account administration: authorization is checked against locked database rows,
// not a role supplied by the client or embedded in a token.
public sealed class MariaDbAccountAdminStore(string connectionString)
{
    public async Task<IReadOnlyList<AccountSummary>?> ListAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT a.account_id,a.username,a.role_name,a.enabled,a.created_utc,p.contact_name,p.email FROM panel_accounts a LEFT JOIN account_contact_profiles p ON p.account_id=a.account_id ORDER BY a.username LIMIT 200";
        var result = new List<AccountSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3), DateTime.SpecifyKind(rows.GetDateTime(4), DateTimeKind.Utc), rows.IsDBNull(5) ? null : rows.GetString(5), rows.IsDBNull(6) ? null : rows.GetString(6)));
        await tx.CommitAsync(token);
        return result;
    }


    public sealed record TemporaryPassword(string Username, string Password);

    // Administrator issues a random temporary password. The owner must replace it at the next sign-in. Sessions and
    // remembered devices are revoked. The plain value is returned once and never stored or logged.
    public async Task<(AccountStateResult Result, TemporaryPassword? Issued)> IssueTemporaryPasswordAsync(Guid actorId, Guid sessionId, Guid targetId, bool enable, CancellationToken token = default)
    {
        if (targetId == Guid.Empty) return (AccountStateResult.NotFound, null);
        var plain = NewTemporaryPassword();
        var hash = new PasswordCredentials().Hash(plain);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using (var admins = conn.CreateCommand())
        {
            admins.Transaction = tx;
            admins.CommandText = "SELECT account_id FROM panel_accounts WHERE role_name='Admin' ORDER BY account_id FOR UPDATE";
            await using var rows = await admins.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) { }
        }
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return (AccountStateResult.Forbidden, null);
        if (actorId == targetId) return (AccountStateResult.Conflict, null);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@target", targetId.ToString("D"));
        cmd.CommandText = "SELECT username,role_name FROM panel_accounts WHERE account_id=@target FOR UPDATE";
        string? username = null;
        await using (var r = await cmd.ExecuteReaderAsync(token)) { if (await r.ReadAsync(token)) username = r.GetString(0); }
        if (username is null) return (AccountStateResult.NotFound, null);
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.Parameters.AddWithValue("@enable", enable ? 1 : 0);
        cmd.CommandText = "UPDATE panel_accounts SET password_hash=@hash,must_change_password=1,enabled=IF(@enable=1,1,enabled) WHERE account_id=@target";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@target AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, targetId, token);
        cmd.CommandText = "DELETE FROM account_login_limits WHERE account_id=@target";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (UUID(),UTC_TIMESTAMP(6),@actor,'account.password.temporary',@target,'success',UUID())";
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, new TemporaryPassword(username, plain));
    }

    // 20 characters from an unambiguous alphabet (no 0/O/1/l/I): about 100 bits, always >= 12 characters.
    public static string NewTemporaryPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return string.Create(20, alphabet, static (span, a) => { for (var i = 0; i < span.Length; i++) span[i] = a[System.Security.Cryptography.RandomNumberGenerator.GetInt32(a.Length)]; });
    }

    public async Task<AccountStateResult> SetEnabledAsync(Guid actorId, Guid sessionId, Guid targetId, bool enabled, CancellationToken token = default)
    {
        if (targetId == Guid.Empty) return AccountStateResult.NotFound;
        await using var conn = MariaDbConnections.Create(connectionString);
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
        // An account that is being removed (reseller or a customer login that goes with it) stays disabled until the removal is cancelled.
        if (enabled && await MariaDbResellerRemovalStore.IsUnderRemovalAsync(conn, tx, targetId.ToString("D"), token)) return AccountStateResult.Conflict;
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
            await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, targetId, token);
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

    public async Task<(AccountStateResult Result, Guid AccountId)> CreateAsync(Guid actorId, Guid sessionId, string? username, string? password, PanelRole role, CancellationToken token = default)
    {
        if (username is not { Length: >= 3 and <= 64 } || !username.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-') ||
            password is not { Length: >= 12 and <= 1024 } || !Enum.IsDefined(role)) throw new ArgumentException("Invalid account parameters.");
        var hash = new PasswordCredentials().Hash(password);
        var id = Guid.NewGuid();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO panel_accounts (account_id,username,password_hash,role_name,enabled,created_utc) VALUES (@id,@user,@hash,@role,1,UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@user", username);
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.Parameters.AddWithValue("@role", role.ToString());
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        await WriteAuditAsync(conn, tx, actorId, id, "account.create", token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<AccountStateResult> SetRoleAsync(Guid actorId, Guid sessionId, Guid targetId, PanelRole role, CancellationToken token = default)
    {
        if (!Enum.IsDefined(role)) throw new ArgumentException("Invalid role.");
        if (targetId == Guid.Empty) return AccountStateResult.NotFound;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using (var admins = conn.CreateCommand())
        {
            admins.Transaction = tx;
            admins.CommandText = "SELECT account_id FROM panel_accounts WHERE role_name='Admin' ORDER BY account_id FOR UPDATE";
            await using var rows = await admins.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) { }
        }
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        if (targetId == actorId && role != PanelRole.Admin) return AccountStateResult.Conflict;
        await using var target = conn.CreateCommand();
        target.Transaction = tx;
        target.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@target FOR UPDATE";
        target.Parameters.AddWithValue("@target", targetId.ToString("D"));
        var previous = await target.ExecuteScalarAsync(token) as string;
        if (previous is null) return AccountStateResult.NotFound;
        if (previous == role.ToString()) return AccountStateResult.Success;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE panel_accounts SET role_name=@role WHERE account_id=@target";
        update.Parameters.AddWithValue("@target", targetId.ToString("D"));
        update.Parameters.AddWithValue("@role", role.ToString());
        await update.ExecuteNonQueryAsync(token);
        // Require explicit tenant assignment after any role change.
        await using var memberships = conn.CreateCommand();
        memberships.Transaction = tx;
        memberships.CommandText = "DELETE FROM account_tenants WHERE account_id=@target";
        memberships.Parameters.AddWithValue("@target", targetId.ToString("D"));
        await memberships.ExecuteNonQueryAsync(token);
        await using var revoke = conn.CreateCommand();
        revoke.Transaction = tx;
        revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@target AND revoked_utc IS NULL";
        revoke.Parameters.AddWithValue("@target", targetId.ToString("D"));
        await revoke.ExecuteNonQueryAsync(token);
        await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, targetId, token);
        await WriteAuditAsync(conn, tx, actorId, targetId, "account.role." + role.ToString().ToLowerInvariant(), token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task WriteAuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid targetId, string action, CancellationToken token)
    {
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        audit.Parameters.AddWithValue("@action", action);
        audit.Parameters.AddWithValue("@target", targetId.ToString("D"));
        audit.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
    }

    public async Task<bool> IsAdminAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        return await AuthorizeAsync(conn, tx, actorId, sessionId, token);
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
