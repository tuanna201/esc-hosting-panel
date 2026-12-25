using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ResetLink(Guid AccountId, string Username, string Email, string Token, DateTime ExpiresUtc);
public sealed record ResetTokenInfo(bool Valid, bool NeedsMfa);

// Email password-reset tokens: 32 random bytes, only the SHA-256 digest is stored, single use, short expiry.
// A new request for an account invalidates its earlier links. Callers never reveal whether an account exists.
public sealed class MariaDbPasswordResetStore(string connectionString)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(45);
    public const int MaxPerAccountPerHour = 3;

    internal static byte[] Digest(string? token) => SHA256.HashData(Encoding.ASCII.GetBytes(token ?? ""));
    internal static bool WellFormed(string? token) => token is { Length: 43 } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // identifier = username or the contact e-mail kept by an administrator. Only enabled accounts with an e-mail get a link.
    public async Task<IReadOnlyList<ResetLink>> IssueAsync(string? identifier, bool ignoreHourlyCap = false, CancellationToken token = default)
    {
        var id = identifier?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > 254) return [];
        var found = new List<(Guid Id, string User, string Email)>();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT a.account_id,a.username,c.email FROM panel_accounts a JOIN account_contact_profiles c ON c.account_id=a.account_id WHERE a.enabled=1 AND (a.username=@id OR LOWER(c.email)=LOWER(@id)) ORDER BY a.username LIMIT 3";
            cmd.Parameters.AddWithValue("@id", id);
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) found.Add((Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2)));
        }
        var links = new List<ResetLink>();
        foreach (var (accountId, user, email) in found)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@a", accountId.ToString("D"));
            cmd.CommandText = "SELECT COUNT(*) FROM password_reset_tokens WHERE account_id=@a AND created_utc>DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)";
            if (!ignoreHourlyCap && Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) >= MaxPerAccountPerHour) continue;
            cmd.CommandText = "UPDATE password_reset_tokens SET used_utc=UTC_TIMESTAMP(6) WHERE account_id=@a AND used_utc IS NULL";
            await cmd.ExecuteNonQueryAsync(token);
            var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
            var expires = DateTime.UtcNow.Add(Lifetime);
            cmd.Parameters.AddWithValue("@d", Digest(secret)); cmd.Parameters.AddWithValue("@e", expires);
            cmd.CommandText = "INSERT INTO password_reset_tokens(token_digest,account_id,created_utc,expires_utc) VALUES(@d,@a,UTC_TIMESTAMP(6),@e)";
            await cmd.ExecuteNonQueryAsync(token);
            cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (UUID(),UTC_TIMESTAMP(6),@a,'auth.password.reset_link',@a,'success',UUID())";
            await cmd.ExecuteNonQueryAsync(token);
            links.Add(new(accountId, user, email, secret, expires));
        }
        await tx.CommitAsync(token);
        return links;
    }

    public async Task<ResetTokenInfo> InspectAsync(string? tokenText, CancellationToken token = default)
    {
        if (!WellFormed(tokenText)) return new(false, false);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM account_totp t WHERE t.account_id=p.account_id AND t.enabled=1) FROM password_reset_tokens p JOIN panel_accounts a ON a.account_id=p.account_id AND a.enabled=1 WHERE p.token_digest=@d AND p.used_utc IS NULL AND p.expires_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@d", Digest(tokenText));
        var v = await cmd.ExecuteScalarAsync(token);
        return v is null ? new(false, false) : new(true, Convert.ToInt32(v) == 1);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
