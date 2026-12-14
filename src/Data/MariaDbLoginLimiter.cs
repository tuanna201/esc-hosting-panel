using MySqlConnector;

namespace Esc.Panel.Data;

// Persistent fixed-window attempt budget. Serialize on account row.
// Unknown usernames do not create rows; the API-wide limiter also applies.
public sealed class MariaDbLoginLimiter(string connectionString)
{
    public async Task<bool> TryReserveAsync(string? username, CancellationToken token = default)
    {
        if (username is not { Length: >= 3 and <= 64 } ||
            !username.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')) return true;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE username=@user FOR UPDATE";
        account.Parameters.AddWithValue("@user", username);
        var id = await account.ExecuteScalarAsync(token);
        if (id is null || id is DBNull) return true;
        await using var init = conn.CreateCommand();
        init.Transaction = tx;
        init.CommandText = "INSERT INTO account_login_limits (account_id,window_started_utc,attempt_count) VALUES (@id,UTC_TIMESTAMP(6),0) ON DUPLICATE KEY UPDATE account_id=account_id";
        init.Parameters.AddWithValue("@id", id);
        await init.ExecuteNonQueryAsync(token);
        await using var reset = conn.CreateCommand();
        reset.Transaction = tx;
        reset.CommandText = "UPDATE account_login_limits SET attempt_count=0,window_started_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND window_started_utc<=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)";
        reset.Parameters.AddWithValue("@id", id);
        await reset.ExecuteNonQueryAsync(token);
        await using var reserve = conn.CreateCommand();
        reserve.Transaction = tx;
        reserve.CommandText = "UPDATE account_login_limits SET attempt_count=attempt_count+1 WHERE account_id=@id AND attempt_count<10";
        reserve.Parameters.AddWithValue("@id", id);
        bool allowed = await reserve.ExecuteNonQueryAsync(token) == 1;
        await tx.CommitAsync(token);
        return allowed;
    }
}
