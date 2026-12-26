using System.Text.Json;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

// Candidate order is advisory; the locked current read below is the capacity boundary.
internal static class MariaDbServerPlacement
{
    internal static async Task<bool> EligibleAsync(MySqlConnection conn,MySqlTransaction tx,string serverId,bool requirePolicy,CancellationToken token)
    {
        PlacementLimits limits;AgentTelemetry? snapshot;bool fresh;
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText=@"SELECT p.maintenance,p.max_sites,p.min_free_disk_bytes,p.max_cpu_percent,p.max_memory_percent,
t.snapshot_json,t.received_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 120 SECOND)
FROM hosting_servers s LEFT JOIN server_placement_policy p ON p.server_id=s.server_id
LEFT JOIN server_telemetry t ON t.server_id=s.server_id
WHERE s.server_id=@server AND s.enabled=1 AND s.platform='windows' AND s.agent_cert_sha256 IS NOT NULL
AND (s.agent_cert_not_after_utc IS NULL OR s.agent_cert_not_after_utc>UTC_TIMESTAMP(6)) FOR UPDATE";
            cmd.Parameters.AddWithValue("@server",serverId);
            await using var r=await cmd.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return false;
            if(r.IsDBNull(0))return !requirePolicy;
            limits=new(r.GetBoolean(0),checked((int)r.GetUInt32(1)),r.GetUInt64(2),r.GetByte(3),r.GetByte(4));
            snapshot=r.IsDBNull(5)?null:JsonSerializer.Deserialize<AgentTelemetry>(r.GetString(5),new JsonSerializerOptions(JsonSerializerDefaults.Web));
            fresh=!r.IsDBNull(6)&&r.GetBoolean(6);
        }
        // A separate locking read sees reservations committed after this transaction's
        // earlier tenant/subscription reads. A snapshot COUNT subquery can undercount.
        await using var count=conn.CreateCommand();count.Transaction=tx;
        count.CommandText=@"SELECT COUNT(*) FROM provisioning_jobs j
LEFT JOIN hosting_websites w ON w.create_job_id=j.job_id
WHERE j.server_id=@server AND (j.state IN ('queued','leased','needsAttention')
OR (j.state='succeeded' AND w.deprovisioned_utc IS NULL)) FOR UPDATE";
        count.Parameters.AddWithValue("@server",serverId);
        var reserved=Convert.ToInt64(await count.ExecuteScalarAsync(token));
        var now=DateTimeOffset.UtcNow;
        return fresh&&ServerHealth.Evaluate(true,true,now,snapshot,limits,reserved,now).Eligible;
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

    // With exactly one enabled Windows server there is nothing to choose. A tenant that has no
    // server assignment yet is attached to it, so a customer created without any manual
    // "assign server" step can still get websites. Tenants that already have assignments
    // (including deliberate ones on a different set of servers) are never changed here.
    internal static async Task<string?> SoleServerAsync(MySqlConnection conn,MySqlTransaction tx,string tenant,CancellationToken token)
    {
        string? only=null;int count=0;
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText="SELECT server_id FROM hosting_servers WHERE platform='windows' AND enabled=1 ORDER BY server_id LIMIT 2";
            await using var r=await cmd.ExecuteReaderAsync(token);
            while(await r.ReadAsync(token)){only=r.GetString(0);count++;}
        }
        if(count!=1||only is null)return null;
        await using var assigned=conn.CreateCommand();assigned.Transaction=tx;
        assigned.CommandText="SELECT server_id FROM tenant_servers WHERE tenant_id=@tenant FOR UPDATE";
        assigned.Parameters.AddWithValue("@tenant",tenant);
        var has=false;var already=false;
        await using(var r=await assigned.ExecuteReaderAsync(token))
            while(await r.ReadAsync(token)){has=true;if(r.GetString(0)==only)already=true;}
        if(already)return only;
        if(has)return null;
        await using var insert=conn.CreateCommand();insert.Transaction=tx;
        insert.CommandText="INSERT INTO tenant_servers (tenant_id,server_id) VALUES (@tenant,@server) ON DUPLICATE KEY UPDATE server_id=VALUES(server_id)";
        insert.Parameters.AddWithValue("@tenant",tenant);insert.Parameters.AddWithValue("@server",only);
        await insert.ExecuteNonQueryAsync(token);
        return only;
    }
}
