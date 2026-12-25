using System.Security.Cryptography;
using System.Text;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed class MariaDbTotpStore(string connectionString, TotpSecretProtector? protector)
{
    // All enrollment and login operations serialize on the account row. Callers
    // must verify the password and, for enrollment, an active session first.
    public async Task<string?> BeginAsync(Guid accountId, Guid sessionId, CancellationToken token = default)
    {
        if (protector is null) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token) ||
            !await ActiveSessionAsync(conn, tx, accountId, sessionId, token)) return null;
        var row = await ReadAsync(conn, tx, accountId, token);
        if (row?.Enabled == true) return null;
        var secret = TotpAuthenticator.CreateSecret();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO account_totp (account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES (@account,@secret,@version,0,-1,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE encrypted_secret=VALUES(encrypted_secret),key_version=VALUES(key_version),last_counter=-1,created_utc=UTC_TIMESTAMP(6)";
            cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
            cmd.Parameters.AddWithValue("@secret", protector.Protect(accountId, secret));
            cmd.Parameters.AddWithValue("@version", protector.KeyVersion);
            await cmd.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
            return TotpAuthenticator.EncodeSecret(secret);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public async Task<IReadOnlyList<string>?> ConfirmAsync(Guid accountId, Guid sessionId, string? code, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token) ||
            !await ActiveSessionAsync(conn, tx, accountId, sessionId, token)) return null;
        var row = await ReadAsync(conn, tx, accountId, token);
        if (row is null || row.Enabled || row.CreatedUtc < DateTime.UtcNow.AddMinutes(-10)) return null;
        var counter = Match(accountId, row, code);
        if (counter is null) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE account_totp SET enabled=1,last_counter=@counter WHERE account_id=@account AND enabled=0";
        cmd.Parameters.AddWithValue("@counter", counter.Value);
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return null;
        await using var revoke = conn.CreateCommand();
        revoke.Transaction = tx;
        revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND revoked_utc IS NULL";
        revoke.Parameters.AddWithValue("@account", accountId.ToString("D"));
        await revoke.ExecuteNonQueryAsync(token);
        await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, accountId, token);
        var codes = await GenerateRecoveryCodesAsync(conn, tx, accountId, token);
        await tx.CommitAsync(token);
        return codes;
    }

    // Login consumes a TOTP counter and creates its session in the same transaction.
    // An enabled enrollment is never bypassed when the encryption key is unavailable.
    public async Task<bool> CreateLoginSessionAsync(Guid accountId, IssuedSession issued, string? code, CancellationToken token = default, string? recoveryCode = null, bool requireMfa = false,
        Action<long, DateTime>? verified = null, VerifiedAccount? login = null, bool skipMfa = false)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token)) return false;
        var row = await ReadAsync(conn, tx, accountId, token);
        // A concurrent reset may have changed the password after VerifyAsync.
        if (login is not null)
        {
            await using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT password_hash FROM panel_accounts WHERE account_id=@id";
            check.Parameters.AddWithValue("@id", accountId.ToString("D"));
            if (login.Id != accountId || login.VerifiedHash is null ||
                !string.Equals(login.VerifiedHash, await check.ExecuteScalarAsync(token) as string, StringComparison.Ordinal)) return false;
        }
        // skipMfa (ESC_PANEL_MFA_DISABLED): password-only sign-in. The stored secret, counter and recovery codes are not touched.
        if (requireMfa && !skipMfa && row?.Enabled != true) return false;
        long? verifiedCounter = null;
        if (!skipMfa && row?.Enabled == true)
        {
            if (!string.IsNullOrEmpty(recoveryCode))
            {
                if (!string.IsNullOrEmpty(code) || !await ConsumeRecoveryCodeAsync(conn, tx, accountId, recoveryCode, token)) return false;
            }
            else
            {
            var counter = Match(accountId, row, code);
            if (counter is null) return false;
            verifiedCounter = counter;
            await using var consume = conn.CreateCommand();
            consume.Transaction = tx;
            consume.CommandText = "UPDATE account_totp SET last_counter=@counter WHERE account_id=@account AND enabled=1 AND last_counter<@counter";
            consume.Parameters.AddWithValue("@counter", counter.Value);
            consume.Parameters.AddWithValue("@account", accountId.ToString("D"));
            if (await consume.ExecuteNonQueryAsync(token) != 1) return false;
            }
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc) SELECT @session,@account,UTC_TIMESTAMP(6),@expires WHERE @expires>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@session", issued.SessionId.ToString("D"));
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@expires", issued.ExpiresUtc);
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        if (verifiedCounter.HasValue) verified?.Invoke(verifiedCounter.Value, row!.CreatedUtc);
        return true;
    }

    // Step-up check for a sensitive action (log in as customer): a fresh authenticator code, never a recovery code.
    // The code is consumed with the same counter rule as sign-in, so it cannot be replayed.
    public async Task<bool> ConsumeStepUpAsync(Guid accountId, string? code, CancellationToken token = default)
    {
        if (protector is null || code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token)) return false;
        var row = await ReadAsync(conn, tx, accountId, token);
        if (row?.Enabled != true || Match(accountId, row, code) is not long counter) return false;
        await using var consume = conn.CreateCommand();
        consume.Transaction = tx;
        consume.CommandText = "UPDATE account_totp SET last_counter=@counter WHERE account_id=@account AND enabled=1 AND last_counter<@counter";
        consume.Parameters.AddWithValue("@counter", counter);
        consume.Parameters.AddWithValue("@account", accountId.ToString("D"));
        if (await consume.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
    }

    private static async Task<IReadOnlyList<string>> GenerateRecoveryCodesAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, CancellationToken token)
    {
        await using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM account_recovery_codes WHERE account_id=@account";
        delete.Parameters.AddWithValue("@account", accountId.ToString("D"));
        await delete.ExecuteNonQueryAsync(token);
        var codes = new List<string>(10);
        for (int i = 0; i < 10; i++)
        {
            string code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO account_recovery_codes (account_id,code_digest,created_utc) VALUES (@account,@digest,UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@account", accountId.ToString("D"));
            insert.Parameters.AddWithValue("@digest", SHA256.HashData(Encoding.ASCII.GetBytes(code)));
            await insert.ExecuteNonQueryAsync(token);
            codes.Add(code);
        }
        return codes;
    }

    public async Task<Guid?> ResetPasswordAsync(string? username, string? recoveryCode, string? code,
        string? newPassword, CancellationToken token = default)
    {
        if (protector is null || !MariaDbAccountStore.ValidUsername(username) ||
            recoveryCode is not { Length: 32 } || !recoveryCode.All(char.IsAsciiHexDigit) ||
            code is not { Length: 6 } || !code.All(char.IsAsciiDigit) ||
            newPassword is not { Length: >= 12 and <= 1024 } || string.IsNullOrWhiteSpace(newPassword)) return null;

        // Pay the hashing cost before lookup, outside the transaction, even for unknown users.
        var hash = new PasswordCredentials().Hash(newPassword);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT account_id FROM panel_accounts WHERE username=@name AND enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@name", username);
        Guid id;
        await using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return null;
            id = reader.GetGuid(0);
        }
        var row = await ReadAsync(conn, tx, id, token);
        if (row?.Enabled != true || Match(id, row, code) is not long counter ||
            !await ConsumeRecoveryCodeAsync(conn, tx, id, recoveryCode, token)) return null;

        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@counter", counter);
        cmd.CommandText = "UPDATE account_totp SET last_counter=@counter WHERE account_id=@id AND enabled=1 AND last_counter<@counter";
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return null;
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.CommandText = "UPDATE panel_accounts SET password_hash=@hash WHERE account_id=@id AND enabled=1";
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return null;
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "UPDATE panel_trusted_devices SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "DELETE FROM account_login_limits WHERE account_id=@id";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(UUID(),UTC_TIMESTAMP(6),@id,'auth.password.reset',@id,'success',UUID())";
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return id;
    }


    // Email reset link: the token proves control of the mailbox; an enrolled authenticator is still required unless
    // MFA is switched off (ESC_PANEL_MFA_DISABLED). Same effects as the recovery-code reset, plus every other link dies.
    public async Task<Guid?> ResetPasswordWithTokenAsync(string? resetToken, string? code, string? newPassword, bool mfaDisabled, CancellationToken token = default)
    {
        if (!MariaDbPasswordResetStore.WellFormed(resetToken) || newPassword is not { Length: >= 12 and <= 1024 } || string.IsNullOrWhiteSpace(newPassword)) return null;
        var hash = new PasswordCredentials().Hash(newPassword);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@d", MariaDbPasswordResetStore.Digest(resetToken));
        cmd.CommandText = "SELECT p.account_id FROM password_reset_tokens p JOIN panel_accounts a ON a.account_id=p.account_id AND a.enabled=1 WHERE p.token_digest=@d AND p.used_utc IS NULL AND p.expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        Guid id;
        await using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return null;
            id = Guid.Parse(reader.GetString(0));
        }
        var row = await ReadAsync(conn, tx, id, token);
        if (row?.Enabled == true && !mfaDisabled)
        {
            if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit) || Match(id, row, code) is not long counter) return null;
            cmd.Parameters.AddWithValue("@counter", counter);
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));
            cmd.CommandText = "UPDATE account_totp SET last_counter=@counter WHERE account_id=@id AND enabled=1 AND last_counter<@counter";
            if (await cmd.ExecuteNonQueryAsync(token) != 1) return null;
        }
        else cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.CommandText = "UPDATE panel_accounts SET password_hash=@hash,must_change_password=0 WHERE account_id=@id AND enabled=1";
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return null;
        cmd.CommandText = "UPDATE password_reset_tokens SET used_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND used_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "UPDATE panel_trusted_devices SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "DELETE FROM account_login_limits WHERE account_id=@id";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(UUID(),UTC_TIMESTAMP(6),@id,'auth.password.reset_email',@id,'success',UUID())";
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return id;
    }

    private static async Task<bool> ConsumeRecoveryCodeAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, string code, CancellationToken token)
    {
        if (code.Length != 32 || !code.All(char.IsAsciiHexDigit)) return false;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE account_recovery_codes SET used_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND code_digest=@digest AND used_utc IS NULL";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@digest", SHA256.HashData(Encoding.ASCII.GetBytes(code.ToUpperInvariant())));
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    private long? Match(Guid accountId, TotpRow row, string? code)
    {
        if (protector is null) return null;
        byte[] secret;
        try { secret = protector.Unprotect(accountId, row.Encrypted, row.KeyVersion); }
        catch (CryptographicException) { return null; }
        try { return TotpAuthenticator.FindMatchingCounter(secret, code, DateTimeOffset.UtcNow, row.LastCounter); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static async Task<bool> LockAccountAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, CancellationToken token)
    {
        if (accountId == Guid.Empty) return false;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static async Task<bool> ActiveSessionAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static async Task<TotpRow?> ReadAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT encrypted_secret,key_version,enabled,last_counter,created_utc FROM account_totp WHERE account_id=@account FOR UPDATE";
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new TotpRow((byte[])reader.GetValue(0), reader.GetUInt16(1), reader.GetBoolean(2), reader.GetInt64(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc))
            : null;
    }

    private sealed record TotpRow(byte[] Encrypted, ushort KeyVersion, bool Enabled, long LastCounter, DateTime CreatedUtc);
}
