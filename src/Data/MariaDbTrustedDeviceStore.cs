using System.Security.Cryptography;
using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;

public sealed record TrustedDeviceSummary(Guid DeviceId, string Label, DateTime CreatedUtc, DateTime LastUsedUtc, DateTime ExpiresUtc);
public sealed record DeviceGrant(string Cookie, Guid DeviceId, DateTime ExpiresUtc);
public sealed record DeviceResume(Guid AccountId, Guid DeviceId, IssuedSession Session, DateTime DeviceExpiresUtc);

// "Remember this device": a random 256-bit secret lives only in an HttpOnly cookie; the database holds
// its SHA-256 digest, so a database leak cannot be replayed. A device is bound to one account, expires,
// can be revoked, and stops working after the MFA window (mfa_verified_utc + trust period) has passed.
public sealed class MariaDbTrustedDeviceStore(string connectionString)
{
    public const string Cookie = "__Host-esc-device";

    public static string NewCookie(Guid deviceId, byte[] secret) => deviceId.ToString("N") + "." + Base64Url(secret);

    public static bool TryParse(string? cookie, out Guid deviceId, out byte[] secret)
    {
        deviceId = Guid.Empty; secret = [];
        if (cookie is not { Length: 76 } || cookie[32] != '.' || !Guid.TryParseExact(cookie[..32], "N", out deviceId) || deviceId == Guid.Empty) return false;
        try
        {
            var text = cookie[33..].Replace('-', '+').Replace('_', '/') + "=";
            secret = Convert.FromBase64String(text);
        }
        catch (FormatException) { return false; }
        return secret.Length == 32;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Called right after a full password + authenticator login. mfaVerifiedUtc starts the MFA window.
    public async Task<DeviceGrant?> CreateAsync(Guid accountId, Guid sessionId, TimeSpan window, string label, string? replaceCookie, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty || window <= TimeSpan.Zero) return null;
        var deviceId = Guid.NewGuid();
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT INTO panel_trusted_devices (device_id,account_id,secret_digest,label,created_utc,last_used_utc,mfa_verified_utc,expires_utc) SELECT @device,s.account_id,@digest,@label,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @window SECOND) FROM panel_sessions s JOIN panel_accounts a ON a.account_id=s.account_id AND a.enabled=1 WHERE s.account_id=@account AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)";
        insert.Parameters.AddWithValue("@device", deviceId.ToString("D"));
        insert.Parameters.AddWithValue("@digest", SHA256.HashData(secret));
        insert.Parameters.AddWithValue("@label", label.Length > 80 ? label[..80] : label);
        insert.Parameters.AddWithValue("@window", (long)window.TotalSeconds);
        insert.Parameters.AddWithValue("@account", accountId.ToString("D"));
        insert.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await insert.ExecuteNonQueryAsync(token) != 1) return null;
        await using var link = conn.CreateCommand();
        link.Transaction = tx;
        link.CommandText = "UPDATE panel_sessions SET device_id=@device WHERE account_id=@account AND session_id=@session";
        link.Parameters.AddWithValue("@device", deviceId.ToString("D"));
        link.Parameters.AddWithValue("@account", accountId.ToString("D"));
        link.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        await link.ExecuteNonQueryAsync(token);
        // The browser's previous device (if any) is replaced, not accumulated.
        if (TryParse(replaceCookie, out var oldId, out _) && oldId != deviceId)
            await RevokeInternalAsync(conn, tx, accountId, oldId, token);
        // Bound the number of trusted devices; the oldest are revoked first.
        await using var trim = conn.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = "SELECT device_id FROM panel_trusted_devices WHERE account_id=@account AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) ORDER BY created_utc DESC,device_id LIMIT 1000 OFFSET @keep";
        trim.Parameters.AddWithValue("@account", accountId.ToString("D"));
        trim.Parameters.AddWithValue("@keep", SessionPolicy.MaxDevicesPerAccount);
        var surplus = new List<Guid>();
        await using (var rows = await trim.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token)) surplus.Add(Guid.Parse(rows.GetString(0)));
        foreach (var id in surplus) await RevokeInternalAsync(conn, tx, accountId, id, token);
        await tx.CommitAsync(token);
        return new(NewCookie(deviceId, secret), deviceId, DateTime.UtcNow.Add(window));
    }

    // Opens a new session from the cookie alone. Denied once the device or its MFA window has expired,
    // the account is disabled, or (when requireMfa) the account no longer has MFA enabled.
    public async Task<DeviceResume?> ResumeAsync(string? cookie, SessionTokenService tokens, SessionPolicy policy, bool requireMfa, CancellationToken token = default)
    {
        if (!TryParse(cookie, out var deviceId, out var secret)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        Guid accountId;
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT account_id FROM panel_trusted_devices WHERE device_id=@device";
            find.Parameters.AddWithValue("@device", deviceId.ToString("D"));
            if (await find.ExecuteScalarAsync(token) is not string text || !Guid.TryParse(text, out accountId)) return null;
        }
        await using var tx = await conn.BeginTransactionAsync(token);
        // Same lock order as login: account row first, then the rows that depend on it.
        await using (var lockAccount = conn.CreateCommand())
        {
            lockAccount.Transaction = tx;
            lockAccount.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
            lockAccount.Parameters.AddWithValue("@account", accountId.ToString("D"));
            if (await lockAccount.ExecuteScalarAsync(token) is null) return null;
        }
        DateTime deviceExpires;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT secret_digest,expires_utc FROM panel_trusted_devices WHERE device_id=@device AND account_id=@account AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
            check.Parameters.AddWithValue("@device", deviceId.ToString("D"));
            check.Parameters.AddWithValue("@account", accountId.ToString("D"));
            await using var row = await check.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) return null;
            var digest = new byte[32];
            if (row.GetBytes(0, 0, digest, 0, 32) != 32 || !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(secret))) return null;
            deviceExpires = DateTime.SpecifyKind(row.GetDateTime(1), DateTimeKind.Utc);
        }
        if (requireMfa)
        {
            await using var mfa = conn.CreateCommand();
            mfa.Transaction = tx;
            mfa.CommandText = "SELECT 1 FROM account_totp WHERE account_id=@account AND enabled=1";
            mfa.Parameters.AddWithValue("@account", accountId.ToString("D"));
            if (await mfa.ExecuteScalarAsync(token) is null) return null;
        }
        var issued = tokens.IssueSession(accountId, policy.MaxLifetime, policy.Idle);
        await using (var create = conn.CreateCommand())
        {
            create.Transaction = tx;
            create.CommandText = "INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc,device_id) VALUES (@session,@account,UTC_TIMESTAMP(6),@expires,@device)";
            create.Parameters.AddWithValue("@session", issued.SessionId.ToString("D"));
            create.Parameters.AddWithValue("@account", accountId.ToString("D"));
            create.Parameters.AddWithValue("@expires", issued.ExpiresUtc);
            create.Parameters.AddWithValue("@device", deviceId.ToString("D"));
            await create.ExecuteNonQueryAsync(token);
        }
        await using (var touch = conn.CreateCommand())
        {
            touch.Transaction = tx;
            touch.CommandText = "UPDATE panel_trusted_devices SET last_used_utc=UTC_TIMESTAMP(6) WHERE device_id=@device";
            touch.Parameters.AddWithValue("@device", deviceId.ToString("D"));
            await touch.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        return new(accountId, deviceId, issued, deviceExpires);
    }

    public async Task<IReadOnlyList<TrustedDeviceSummary>> ListAsync(Guid accountId, CancellationToken token = default)
    {
        if (accountId == Guid.Empty) return [];
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT d.device_id,d.label,d.created_utc,d.last_used_utc,d.expires_utc FROM panel_trusted_devices d JOIN panel_accounts a ON a.account_id=d.account_id AND a.enabled=1 WHERE d.account_id=@account AND d.revoked_utc IS NULL AND d.expires_utc>UTC_TIMESTAMP(6) ORDER BY d.created_utc DESC,d.device_id LIMIT 50";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var result = new List<TrustedDeviceSummary>();
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token))
            result.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), Utc(rows, 2), Utc(rows, 3), Utc(rows, 4)));
        return result;
    }

    // Revokes the device and every session that was opened through it.
    public async Task<bool> RevokeAsync(Guid accountId, Guid deviceId, CancellationToken token = default)
    {
        if (accountId == Guid.Empty || deviceId == Guid.Empty) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var revoked = await RevokeInternalAsync(conn, tx, accountId, deviceId, token);
        await tx.CommitAsync(token);
        return revoked;
    }

    public async Task<bool> RevokeByCookieAsync(Guid accountId, string? cookie, CancellationToken token = default) =>
        TryParse(cookie, out var id, out _) && await RevokeAsync(accountId, id, token);

    // For security-relevant account changes (password reset, role/tenant/MFA change, disable).
    internal static async Task RevokeAllAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE panel_trusted_devices SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> RevokeInternalAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid deviceId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE panel_trusted_devices SET revoked_utc=UTC_TIMESTAMP(6) WHERE device_id=@device AND account_id=@account AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@device", deviceId.ToString("D"));
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var changed = await cmd.ExecuteNonQueryAsync(token) == 1;
        if (changed)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE device_id=@device AND account_id=@account AND revoked_utc IS NULL";
            cmd.Parameters.AddWithValue("@device", deviceId.ToString("D"));
            cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(token);
        }
        return changed;
    }

    private static DateTime Utc(MySqlDataReader rows, int index) => DateTime.SpecifyKind(rows.GetDateTime(index), DateTimeKind.Utc);
}
