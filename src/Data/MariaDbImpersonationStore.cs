using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;

public sealed record ImpersonationGrant(Guid TargetId, string TargetUsername, PanelRole TargetRole, string AdminUsername);

// "Log in as customer/reseller". The impersonation session is a panel_sessions row of the target account that
// points at the administrator and the administrator's own session; MariaDbSessionStore.IsActiveAsync treats it as
// valid only while that administrator session is. All eligibility rules are enforced here in one transaction.
public sealed class MariaDbImpersonationStore(string connectionString)
{
    public async Task<string?> UsernameAsync(Guid accountId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT username FROM panel_accounts WHERE account_id=@id";
        cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    // Returns null when refused: administrator, administrator session or target not eligible. Any earlier
    // impersonation session of the same administrator session is revoked first (one at a time).
    public async Task<ImpersonationGrant?> StartAsync(Guid adminId, Guid adminSessionId, Guid targetId, IssuedSession issued, CancellationToken token = default)
    {
        if (adminId == Guid.Empty || adminSessionId == Guid.Empty || targetId == Guid.Empty || adminId == targetId ||
            issued.ExpiresUtc.Kind != DateTimeKind.Utc || issued.ExpiresUtc <= DateTime.UtcNow || issued.ExpiresUtc > DateTime.UtcNow.AddHours(1)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var admin = conn.CreateCommand();
        admin.Transaction = tx;
        admin.CommandText = "SELECT a.username FROM panel_accounts a JOIN panel_sessions s ON s.account_id=a.account_id WHERE a.account_id=@admin AND a.role_name='Admin' AND a.enabled=1 AND s.session_id=@session AND s.impersonator_session_id IS NULL AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        admin.Parameters.AddWithValue("@admin", adminId.ToString("D"));
        admin.Parameters.AddWithValue("@session", adminSessionId.ToString("D"));
        if (await admin.ExecuteScalarAsync(token) is not string adminName) return null;
        await using var target = conn.CreateCommand();
        target.Transaction = tx;
        target.CommandText = "SELECT username,role_name FROM panel_accounts WHERE account_id=@target AND enabled=1 AND role_name IN ('Customer','Reseller') FOR UPDATE";
        target.Parameters.AddWithValue("@target", targetId.ToString("D"));
        string username; PanelRole role;
        await using (var row = await target.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token) || !Enum.TryParse(row.GetString(1), false, out role)) return null;
            username = row.GetString(0);
        }
        await using var revoke = conn.CreateCommand();
        revoke.Transaction = tx;
        revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE impersonator_session_id=@session AND revoked_utc IS NULL";
        revoke.Parameters.AddWithValue("@session", adminSessionId.ToString("D"));
        await revoke.ExecuteNonQueryAsync(token);
        await using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc,impersonator_account_id,impersonator_session_id) VALUES (@session,@target,UTC_TIMESTAMP(6),@expires,@admin,@parent)";
        insert.Parameters.AddWithValue("@session", issued.SessionId.ToString("D"));
        insert.Parameters.AddWithValue("@target", targetId.ToString("D"));
        insert.Parameters.AddWithValue("@expires", issued.ExpiresUtc);
        insert.Parameters.AddWithValue("@admin", adminId.ToString("D"));
        insert.Parameters.AddWithValue("@parent", adminSessionId.ToString("D"));
        if (await insert.ExecuteNonQueryAsync(token) != 1) return null;
        await tx.CommitAsync(token);
        return new(targetId, username, role, adminName);
    }

    // Ends one impersonation session (the "Thoát" button). Only an impersonation row is touched, never a normal session.
    public async Task<bool> StopAsync(Guid targetId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@target AND session_id=@session AND impersonator_session_id IS NOT NULL AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@target", targetId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    // Used by administrator sign-out. (IsActiveAsync would reject these anyway once the parent is revoked.)
    public async Task<int> RevokeForAdminSessionAsync(Guid adminSessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE impersonator_session_id=@session AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@session", adminSessionId.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(token);
    }

    // The administrator behind an impersonation session, for the audit trail.
    public async Task<Guid?> AdministratorAsync(Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT impersonator_account_id FROM panel_sessions WHERE session_id=@session AND impersonator_session_id IS NOT NULL";
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is string text && Guid.TryParse(text, out var id) ? id : null;
    }
}
