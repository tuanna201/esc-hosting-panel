using MySqlConnector;

namespace Esc.Panel.Data;

internal static class MariaDbQuotaSuspension
{
    internal static async Task ReconcileAsync(MySqlConnection conn,MySqlTransaction tx,Guid subscriptionId,string actor,CancellationToken token)
    {
        string status,current;int diskMb,bandwidthMb;
        await using(var sub=conn.CreateCommand())
        {
            sub.Transaction=tx;
            sub.CommandText=@"SELECT s.status,s.quota_state,p.disk_quota_mb,p.bandwidth_quota_mb_month
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE s.subscription_id=@subscription FOR UPDATE";
            sub.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await using var r=await sub.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return;
            status=r.GetString(0);current=r.GetString(1);diskMb=checked((int)r.GetUInt32(2));bandwidthMb=checked((int)r.GetUInt32(3));
        }

        ulong disk=0,bandwidth=0;
        await using(var usage=conn.CreateCommand())
        {
            usage.Transaction=tx;
            usage.CommandText=@"SELECT COALESCE(SUM(u.disk_bytes),0),
COALESCE(SUM(CASE WHEN u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes ELSE 0 END),0)
FROM hosting_websites w LEFT JOIN website_resource_usage u ON u.site_id=w.site_id
WHERE w.subscription_id=@subscription";
            usage.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await using var r=await usage.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token)){disk=Convert.ToUInt64(r.GetValue(0));bandwidth=Convert.ToUInt64(r.GetValue(1));}
        }
        var diskExceeded=disk>=checked((ulong)diskMb*1024UL*1024UL);
        var bandwidthExceeded=bandwidth>=checked((ulong)bandwidthMb*1024UL*1024UL);
        var desired=diskExceeded&&bandwidthExceeded?"diskBandwidth":diskExceeded?"disk":bandwidthExceeded?"bandwidth":"normal";
        if(!string.Equals(current,desired,StringComparison.Ordinal))
        {
            await using var update=conn.CreateCommand();update.Transaction=tx;
            update.CommandText="UPDATE hosting_subscriptions SET quota_state=@state,quota_changed_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@subscription";
            update.Parameters.AddWithValue("@state",desired);update.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await update.ExecuteNonQueryAsync(token);
            await AuditAsync(conn,tx,actor,"hosting.subscription.quota."+desired,subscriptionId.ToString("D"),subscriptionId,token);
        }

        var sites=new List<Guid>();
        await using(var site=conn.CreateCommand())
        {
            site.Transaction=tx;
            site.CommandText=@"SELECT w.site_id
FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
WHERE w.subscription_id=@subscription ORDER BY w.site_id FOR UPDATE";
            site.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await using var r=await site.ExecuteReaderAsync(token);while(await r.ReadAsync(token))sites.Add(Guid.Parse(r.GetString(0)));
        }

        foreach(var siteId in sites)
        {
            await using var active=conn.CreateCommand();active.Transaction=tx;
            active.CommandText="SELECT operation_id FROM website_operations WHERE site_id=@site AND state IN('queued','leased','needsAttention') LIMIT 1 FOR UPDATE";
            active.Parameters.AddWithValue("@site",siteId.ToString("D"));
            if(await active.ExecuteScalarAsync(token) is not null)continue;

            string? lastKind=null,lastReason=null,lastState=null;
            await using(var last=conn.CreateCommand())
            {
                last.Transaction=tx;
                last.CommandText="SELECT operation_kind,operation_reason,state FROM website_operations WHERE site_id=@site ORDER BY created_utc DESC,operation_id DESC LIMIT 1";
                last.Parameters.AddWithValue("@site",siteId.ToString("D"));
                await using var r=await last.ExecuteReaderAsync(token);
                if(await r.ReadAsync(token)){lastKind=r.GetString(0);lastReason=r.GetString(1);lastState=r.GetString(2);}
            }

            string? kind=null;
            if(desired!="normal")
            {
                if(!(lastKind=="stop"&&lastReason=="quota"&&lastState=="succeeded"))kind="stop";
            }
            else if(status=="active"&&lastKind=="stop"&&lastReason=="quota"&&lastState=="succeeded")kind="start";
            if(kind is null)continue;

            var opId=Guid.NewGuid();
            await using var op=conn.CreateCommand();op.Transaction=tx;
            op.CommandText=@"INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,operation_reason,state,idempotency_key,created_utc)
VALUES(@id,@site,@actor,@kind,'quota','queued',@key,UTC_TIMESTAMP(6))";
            op.Parameters.AddWithValue("@id",opId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));
            op.Parameters.AddWithValue("@actor",actor);op.Parameters.AddWithValue("@kind",kind);
            op.Parameters.AddWithValue("@key","quota-"+desired+"-"+subscriptionId.ToString("N")+"-"+siteId.ToString("N")+"-"+Guid.NewGuid().ToString("N"));
            await op.ExecuteNonQueryAsync(token);
            await AuditAsync(conn,tx,actor,"hosting.subscription.quota.website."+kind,siteId.ToString("D"),subscriptionId,token);
        }
    }

    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,string actor,string action,string target,Guid correlation,CancellationToken token)
    {
        await using var a=conn.CreateCommand();a.Transaction=tx;
        a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@c)";
        a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@actor",actor);
        a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));
        await a.ExecuteNonQueryAsync(token);
    }
}
