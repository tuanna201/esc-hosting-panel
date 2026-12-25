using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record SslNoticeRow(Guid NoticeId, Guid SiteId, string TenantId, string CustomerName, string Hostname, DateTime NotAfterUtc, int ThresholdDays, DateTime CreatedUtc, DateTime? AcknowledgedUtc);

// Expiry notices for the admin Alert Center. Generation is idempotent: the unique key (site, certificate expiry, threshold) means a
// notice is created once per threshold per certificate, however often the worker runs.
public sealed class MariaDbSslNotices(string connectionString)
{
    // threshold: maps (notAfter, now) to the bucket; injected so Data does not depend on Core.
    public async Task<int> GenerateAsync(Func<DateTime, DateTime, int?> threshold, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        var candidates = new List<(Guid Site, string Host, DateTime NotAfter)>();
        await using (var cmd = conn.CreateCommand())
        {
            // Newest issued certificate of each active website, with its primary hostname.
            cmd.CommandText = @"SELECT w.site_id,d.hostname,(SELECT MAX(i.not_after_utc) FROM website_ssl_orders i WHERE i.site_id=w.site_id AND i.state='issued' AND i.not_after_utc IS NOT NULL)
FROM hosting_websites w JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
WHERE w.deprovisioned_utc IS NULL LIMIT 5000";
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                if (!reader.IsDBNull(2)) candidates.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)));
        }
        var now = DateTime.UtcNow;
        var created = 0;
        foreach (var (site, host, notAfter) in candidates)
        {
            if (threshold(notAfter, now) is not { } bucket) continue;
            await using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT IGNORE INTO ssl_expiry_notices (notice_id,site_id,hostname,not_after_utc,threshold_days,created_utc) VALUES (@id,@site,@host,@na,@th,UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("@site", site.ToString("D"));
            insert.Parameters.AddWithValue("@host", host);
            insert.Parameters.AddWithValue("@na", notAfter);
            insert.Parameters.AddWithValue("@th", bucket);
            created += await insert.ExecuteNonQueryAsync(token);
        }
        return created;
    }
}
