using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ServerPlacementPolicy(string Group, bool Maintenance, int MaxSites, ulong MinFreeDiskBytes, int MaxCpuPercent, int MaxMemoryPercent);
public sealed record ServerFleetSummary(string ServerId, bool Enabled, bool CertificateAssigned, DateTime? ReceivedUtc,
    AgentTelemetry? Snapshot, ServerPlacementPolicy? Policy, long ReservedSites, ServerHealthResult Health);

public sealed partial class MariaDbWindowsServerStore
{
    public async Task<IReadOnlyList<ServerFleetSummary>?> FleetAsync(Guid actor, Guid session, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return null;
        var result = await ReadFleetAsync(conn, tx, token);
        await tx.CommitAsync(token); return result;
    }

    internal static async Task<IReadOnlyList<ServerFleetSummary>> ReadFleetAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = @"SELECT s.server_id,s.enabled,(s.agent_cert_sha256 IS NOT NULL AND (s.agent_cert_not_after_utc IS NULL OR s.agent_cert_not_after_utc>UTC_TIMESTAMP(6))),t.received_utc,t.snapshot_json,
p.group_code,p.maintenance,p.max_sites,p.min_free_disk_bytes,p.max_cpu_percent,p.max_memory_percent,
(SELECT COUNT(*) FROM provisioning_jobs j WHERE j.server_id=s.server_id AND
(j.state IN ('queued','leased','needsAttention') OR (j.state='succeeded' AND
NOT EXISTS(SELECT 1 FROM hosting_websites w WHERE w.create_job_id=j.job_id AND w.deprovisioned_utc IS NOT NULL)))),UTC_TIMESTAMP(6)
FROM hosting_servers s LEFT JOIN server_telemetry t ON t.server_id=s.server_id
LEFT JOIN server_placement_policy p ON p.server_id=s.server_id
WHERE s.platform='windows' ORDER BY s.server_id LIMIT 200";
        var result = new List<ServerFleetSummary>();
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            DateTime? received = r.IsDBNull(3) ? null : DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc);
            var snapshot = r.IsDBNull(4) ? null : JsonSerializer.Deserialize<AgentTelemetry>(r.GetString(4), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var policy = r.IsDBNull(5) ? null : new ServerPlacementPolicy(r.GetString(5),r.GetBoolean(6),checked((int)r.GetUInt32(7)),r.GetUInt64(8),r.GetByte(9),r.GetByte(10));
            var count = Convert.ToInt64(r.GetValue(11));
            var limits = policy is null ? null : new PlacementLimits(policy.Maintenance,policy.MaxSites,policy.MinFreeDiskBytes,policy.MaxCpuPercent,policy.MaxMemoryPercent);
            var health = ServerHealth.Evaluate(r.GetBoolean(1),r.GetBoolean(2),received,snapshot,limits,count,DateTime.SpecifyKind(r.GetDateTime(12),DateTimeKind.Utc));
            result.Add(new(r.GetString(0),r.GetBoolean(1),r.GetBoolean(2),received,snapshot,policy,count,health));
        }
        return result;
    }
}
