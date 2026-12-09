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
        await using var connection = new MySqlConnection(connectionString);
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
    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
}
