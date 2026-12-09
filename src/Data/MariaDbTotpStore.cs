using System.Security.Cryptography;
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
        await using var conn = new MySqlConnection(connectionString);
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

    public async Task<bool> ConfirmAsync(Guid accountId, Guid sessionId, string? code, CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token) ||
            !await ActiveSessionAsync(conn, tx, accountId, sessionId, token)) return false;
        var row = await ReadAsync(conn, tx, accountId, token);
        if (row is null || row.Enabled || row.CreatedUtc < DateTime.UtcNow.AddMinutes(-10)) return false;
        var counter = Match(accountId, row, code);
        if (counter is null) return false;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE account_totp SET enabled=1,last_counter=@counter WHERE account_id=@account AND enabled=0";
        cmd.Parameters.AddWithValue("@counter", counter.Value);
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return false;
        await using var revoke = conn.CreateCommand();
        revoke.Transaction = tx;
        revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND revoked_utc IS NULL";
        revoke.Parameters.AddWithValue("@account", accountId.ToString("D"));
        await revoke.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return true;
    }

    // Login consumes a TOTP counter and creates its session in the same transaction.
    // An enabled enrollment is never bypassed when the encryption key is unavailable.
    public async Task<bool> CreateLoginSessionAsync(Guid accountId, IssuedSession issued, string? code, CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await LockAccountAsync(conn, tx, accountId, token)) return false;
        var row = await ReadAsync(conn, tx, accountId, token);
        if (row?.Enabled == true)
        {
            var counter = Match(accountId, row, code);
            if (counter is null) return false;
            await using var consume = conn.CreateCommand();
            consume.Transaction = tx;
            consume.CommandText = "UPDATE account_totp SET last_counter=@counter WHERE account_id=@account AND enabled=1 AND last_counter<@counter";
            consume.Parameters.AddWithValue("@counter", counter.Value);
            consume.Parameters.AddWithValue("@account", accountId.ToString("D"));
            if (await consume.ExecuteNonQueryAsync(token) != 1) return false;
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc) SELECT @session,@account,UTC_TIMESTAMP(6),@expires WHERE @expires>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@session", issued.SessionId.ToString("D"));
        cmd.Parameters.AddWithValue("@account", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@expires", issued.ExpiresUtc);
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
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
