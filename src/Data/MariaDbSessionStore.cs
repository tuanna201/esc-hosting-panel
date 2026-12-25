using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;

public sealed record SessionSummary(Guid SessionId, DateTime CreatedUtc, DateTime ExpiresUtc);
public sealed record SessionExtension(DateTime ExpiresUtc, DateTime MaxUtc);

// Persistent session registry. A signed JWT alone is not sufficient for API access.
public sealed class MariaDbSessionStore(string connectionString)
{
    public async Task<bool> CreateAsync(Guid accountId, Guid sessionId, DateTime expiresUtc, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty || expiresUtc.Kind != DateTimeKind.Utc || expiresUtc <= DateTime.UtcNow || expiresUtc > DateTime.UtcNow.Add(SessionTokenService.MaxDuration)) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc) SELECT @session,account_id,UTC_TIMESTAMP(6),@expires FROM panel_accounts WHERE account_id=@account AND enabled=1 AND @expires>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@expires", expiresUtc);
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    // An impersonation session (log in as customer/reseller) is only active while the administrator session
    // that started it is, and the token's "impersonator" claim must agree with the session row.
    public async Task<bool> IsActiveAsync(Guid accountId, Guid sessionId, CancellationToken token = default) => await IsActiveAsync(accountId, sessionId, false, token);

    public async Task<bool> IsActiveAsync(Guid accountId, Guid sessionId, bool impersonation, CancellationToken token = default) => await IsActiveAsync(accountId, sessionId, impersonation, false, token);

    // allowPasswordChange: true only for the few routes an account with a temporary password may call.
    public async Task<bool> IsActiveAsync(Guid accountId, Guid sessionId, bool impersonation, bool allowPasswordChange, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM panel_sessions s JOIN panel_accounts a ON a.account_id=s.account_id AND a.enabled=1 AND (a.must_change_password=0 OR @pending=1) WHERE s.account_id=@account AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) AND (s.impersonator_session_id IS NOT NULL)=@imp AND (s.impersonator_session_id IS NULL OR EXISTS (SELECT 1 FROM panel_sessions p JOIN panel_accounts pa ON pa.account_id=p.account_id AND pa.enabled=1 AND pa.role_name='Admin' WHERE p.session_id=s.impersonator_session_id AND p.account_id=s.impersonator_account_id AND p.impersonator_session_id IS NULL AND p.revoked_utc IS NULL AND p.expires_utc>UTC_TIMESTAMP(6)))";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        cmd.Parameters.AddWithValue("@imp", impersonation);
        cmd.Parameters.AddWithValue("@pending", allowPasswordChange ? 1 : 0);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    // Slides the idle window forward without ever passing the hard cap or shortening the session.
    // Returns null when the session is not active (expired, revoked, account disabled or past the cap).
    public async Task<SessionExtension?> ExtendAsync(Guid accountId, Guid sessionId, SessionPolicy policy, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE panel_sessions s JOIN panel_accounts a ON a.account_id=s.account_id AND a.enabled=1 SET s.expires_utc=GREATEST(s.expires_utc,LEAST(DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @idle SECOND),DATE_ADD(s.created_utc,INTERVAL @max SECOND))) WHERE s.account_id=@account AND s.session_id=@session AND s.impersonator_session_id IS NULL AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) AND DATE_ADD(s.created_utc,INTERVAL @max SECOND)>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@idle", (long)policy.Idle.TotalSeconds);
        cmd.Parameters.AddWithValue("@max", (long)policy.MaxLifetime.TotalSeconds);
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT s.expires_utc,s.created_utc FROM panel_sessions s JOIN panel_accounts a ON a.account_id=s.account_id AND a.enabled=1 WHERE s.account_id=@account AND s.session_id=@session AND s.impersonator_session_id IS NULL AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        await using var row = await cmd.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        var expires = DateTime.SpecifyKind(row.GetDateTime(0), DateTimeKind.Utc);
        return new(expires, DateTime.SpecifyKind(row.GetDateTime(1), DateTimeKind.Utc) + policy.MaxLifetime);
    }

    public async Task<IReadOnlyList<SessionSummary>> ListActiveAsync(Guid accountId, CancellationToken token = default)
    {
        if (accountId == Guid.Empty) return Array.Empty<SessionSummary>();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT s.session_id,s.created_utc,s.expires_utc FROM panel_sessions s JOIN panel_accounts a ON a.account_id=s.account_id AND a.enabled=1 WHERE s.account_id=@account AND s.impersonator_session_id IS NULL AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) ORDER BY s.created_utc DESC,s.session_id LIMIT 100";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var result = new List<SessionSummary>();
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            result.Add(new SessionSummary(Guid.Parse(rows.GetString(0)), DateTime.SpecifyKind(rows.GetDateTime(1), DateTimeKind.Utc), DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc)));
        return result;
    }

    public async Task<bool> RevokeAsync(Guid accountId, Guid sessionId, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }
}
