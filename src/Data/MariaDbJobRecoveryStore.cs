using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record JobRecoveryResult(int Recovered);

public sealed class MariaDbJobRecoveryStore(string connectionString)
{
    // An expired lease does not prove that IIS changes were rolled back.
    // Quarantine expired jobs instead of requeueing them automatically.
    public async Task<JobRecoveryResult?> QuarantineExpiredAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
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
        await using var select = conn.CreateCommand();
        select.Transaction = tx;
        select.CommandText = "SELECT job_id FROM provisioning_jobs WHERE platform='windows' AND state='leased' AND (lease_until_utc IS NULL OR lease_until_utc<=UTC_TIMESTAMP(6)) ORDER BY created_utc,job_id LIMIT 100 FOR UPDATE SKIP LOCKED";
        var ids = new List<string>();
        await using (var reader = await select.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) ids.Add(reader.GetString(0));
        var count = 0;
        foreach (var id in ids)
        {
            await using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE provisioning_jobs SET state='needsAttention',lease_token=NULL,lease_until_utc=NULL WHERE job_id=@id AND state='leased' AND (lease_until_utc IS NULL OR lease_until_utc<=UTC_TIMESTAMP(6))";
            update.Parameters.AddWithValue("@id", id);
            if (await update.ExecuteNonQueryAsync(token) != 1) continue;
            await using var audit = conn.CreateCommand();
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'job.lease.expired',@job,'success',@job)";
            audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor", actorId.ToString("D"));
            audit.Parameters.AddWithValue("@job", id);
            await audit.ExecuteNonQueryAsync(token);
            count++;
        }
        await tx.CommitAsync(token);
        return new(count);
    }
}
