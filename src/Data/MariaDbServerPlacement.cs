using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

// Placement is advisory until the selected server row is locked by provisioning.
internal static class MariaDbServerPlacement
{
    internal static async Task<bool> EligibleAsync(MySqlConnection conn,MySqlTransaction tx,string serverId,bool requirePolicy,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"SELECT p.maintenance,p.max_sites,p.min_free_disk_bytes,p.max_cpu_percent,p.max_memory_percent,
t.snapshot_json,t.received_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 120 SECOND),
(SELECT COUNT(*) FROM provisioning_jobs j WHERE j.server_id=s.server_id AND
(j.state IN ('queued','leased','needsAttention') OR (j.state='succeeded' AND
NOT EXISTS(SELECT 1 FROM hosting_websites w WHERE w.create_job_id=j.job_id AND w.deprovisioned_utc IS NOT NULL))))
FROM hosting_servers s LEFT JOIN server_placement_policy p ON p.server_id=s.server_id
LEFT JOIN server_telemetry t ON t.server_id=s.server_id
WHERE s.server_id=@server AND s.enabled=1 AND s.platform='windows' AND s.agent_cert_sha256 IS NOT NULL FOR UPDATE";
        cmd.Parameters.AddWithValue("@server",serverId);
        await using var r=await cmd.ExecuteReaderAsync(token);
        if(!await r.ReadAsync(token))return false;
        if(r.IsDBNull(0))return !requirePolicy;
        if(r.GetBoolean(0)||r.IsDBNull(5)||r.IsDBNull(6)||!r.GetBoolean(6)||Convert.ToInt64(r.GetValue(7))>=r.GetUInt32(1))return false;
        var snapshot=JsonSerializer.Deserialize<AgentTelemetry>(r.GetString(5),new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if(snapshot?.Host is null||snapshot.Host.CpuPercent is not double cpu||snapshot.Host.Memory is not {TotalBytes:>0} memory||
           snapshot.Host.Disks is not {Count:>0} disks||snapshot.Services is null)return false;
        return cpu<=r.GetByte(3)&&100.0*(memory.TotalBytes-memory.AvailableBytes)/memory.TotalBytes<=r.GetByte(4)
            && disks.All(d=>d.AvailableBytes>=0&&(ulong)d.AvailableBytes>=r.GetUInt64(2))
            && snapshot.Services.Any(s=>s.Name=="W3SVC"&&s.State=="running")
            && snapshot.Services.Any(s=>s.Name=="WAS"&&s.State=="running");
    }

    internal static async Task<string?> SelectAsync(MySqlConnection conn,MySqlTransaction tx,string tenant,Guid subscription,CancellationToken token)
    {
        var ids=new List<string>();
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText=@"SELECT s.server_id
FROM hosting_servers s JOIN tenant_servers t ON t.server_id=s.server_id AND t.tenant_id=@tenant
JOIN hosting_subscriptions sub ON sub.subscription_id=@subscription AND sub.tenant_id=t.tenant_id
JOIN server_placement_policy p ON p.server_id=s.server_id AND p.maintenance=0
WHERE s.platform='windows' AND s.enabled=1 AND (sub.server_id IS NULL OR sub.server_id=s.server_id)
AND sub.status='active' AND sub.quota_state='normal'
ORDER BY (SELECT COUNT(*) FROM hosting_websites w WHERE w.server_id=s.server_id AND w.deprovisioned_utc IS NULL),s.server_id LIMIT 200";
            cmd.Parameters.AddWithValue("@tenant",tenant);cmd.Parameters.AddWithValue("@subscription",subscription.ToString("D"));
            await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))ids.Add(r.GetString(0));
        }
        foreach(var id in ids)
            if(await EligibleAsync(conn,tx,id,true,token))return id;
        return null;
    }
}
