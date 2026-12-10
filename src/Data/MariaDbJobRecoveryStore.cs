using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record JobRecoveryResult(int Recovered);

public sealed class MariaDbJobRecoveryStore(string connectionString)
{
    // An expired lease does not prove that IIS changes were rolled back.
    // Quarantine expired jobs instead of requeueing them automatically.
    public async Task<JobRecoveryResult?> QuarantineExpiredAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var actor = conn.CreateCommand();
        actor.Transaction = tx;
        actor.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        actor.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await actor.ExecuteScalarAsync(token) is null) return null;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE session_id=@session AND account_id=@actor AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return null;
        var count = await MariaDbAgentQuarantine.QuarantineAsync(conn,tx,actorId,null,true,token);
        await tx.CommitAsync(token);
        return new(count);
    }
}
