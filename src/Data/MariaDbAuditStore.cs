using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record AuditEvent(Guid EventId, DateTimeOffset OccurredUtc, string ActorId, string Action, string? TargetId, string Outcome, Guid CorrelationId);
public sealed class MariaDbAuditStore(string connectionString)
{
    public async Task AppendAsync(AuditEvent entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.EventId == Guid.Empty || entry.CorrelationId == Guid.Empty || !Valid(entry.ActorId, 128) || !Valid(entry.Action, 96) || (entry.TargetId is not null && !Valid(entry.TargetId, 128)) || entry.Outcome is not ("success" or "failure" or "denied"))
            throw new ArgumentException("Invalid audit event.", nameof(entry));
        await using var connection = MariaDbConnections.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO audit_events (event_id, occurred_utc, actor_id, action_name, target_id, outcome, correlation_id) VALUES (@event, @time, @actor, @action, @target, @outcome, @correlation)";
        command.Parameters.AddWithValue("@event", entry.EventId.ToString("D"));
        command.Parameters.AddWithValue("@time", entry.OccurredUtc.UtcDateTime);
        command.Parameters.AddWithValue("@actor", entry.ActorId);
        command.Parameters.AddWithValue("@action", entry.Action);
        command.Parameters.AddWithValue("@target", (object?)entry.TargetId ?? DBNull.Value);
        command.Parameters.AddWithValue("@outcome", entry.Outcome);
        command.Parameters.AddWithValue("@correlation", entry.CorrelationId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
    // Read access is restricted to an active administrator session. Return only
    // structured audit fields, never request bodies, credentials or certificate data.
    public async Task<IReadOnlyList<AuditEvent>?> ListAsync(Guid actorId, Guid sessionId, string? action, string? outcome, int limit = 100, CancellationToken token = default)
    {
        if (limit is < 1 or > 200 || (action is not null && !Valid(action, 96)) ||
            (outcome is not null && outcome is not ("success" or "failure" or "denied")))
            throw new ArgumentException("Invalid audit filters.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND role_name='Admin' AND enabled=1 FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return null;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE session_id=@session AND account_id=@actor AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id FROM audit_events WHERE (@action IS NULL OR action_name=@action) AND (@outcome IS NULL OR outcome=@outcome) ORDER BY occurred_utc DESC,event_id DESC LIMIT @limit";
        cmd.Parameters.AddWithValue("@action", (object?)action ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@outcome", (object?)outcome ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@limit", limit);
        var events = new List<AuditEvent>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                events.Add(new(Guid.Parse(rows.GetString(0)), new DateTimeOffset(DateTime.SpecifyKind(rows.GetDateTime(1), DateTimeKind.Utc)), rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetString(5), Guid.Parse(rows.GetString(6))));
        await tx.CommitAsync(token);
        return events;
    }

    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
}
