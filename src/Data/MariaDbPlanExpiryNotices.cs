using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record PlanNoticeRow(Guid NoticeId, Guid SubscriptionId, string TenantId, string CustomerName, string DisplayName, DateTime EndsUtc, int ThresholdDays, DateTime CreatedUtc, DateTime? AcknowledgedUtc);

// Hosting-plan end-date reminders for the admin Alert Center. In-panel only (no email). Generation is idempotent.
public sealed class MariaDbPlanExpiryNotices(string connectionString)
{
    // threshold maps (endsUtc, now) to a bucket; injected so Data does not depend on Core.
    public async Task<int> GenerateAsync(Func<DateTime, DateTime, int?> threshold, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        var candidates = new List<(Guid Id, DateTime Ends)>();
        await using (var cmd = conn.CreateCommand())
        {
            // Active subscriptions that have an end date within reach (already ended ones get the "ended" notice once, up to 30 days back).
            cmd.CommandText = @"SELECT subscription_id,ends_utc FROM hosting_subscriptions
WHERE status='active' AND ends_utc IS NOT NULL AND ends_utc<=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 31 DAY) AND ends_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 30 DAY) LIMIT 5000";
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) candidates.Add((Guid.Parse(reader.GetString(0)), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)));
        }
        var now = DateTime.UtcNow;
        var created = 0;
        foreach (var (id, ends) in candidates)
        {
            if (threshold(ends, now) is not { } bucket) continue;
            await using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT IGNORE INTO plan_expiry_notices (notice_id,subscription_id,ends_utc,threshold_days,created_utc) VALUES (@id,@sub,@ends,@th,UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("@sub", id.ToString("D"));
            insert.Parameters.AddWithValue("@ends", ends);
            insert.Parameters.AddWithValue("@th", bucket);
            created += await insert.ExecuteNonQueryAsync(token);
        }
        return created;
    }
}
