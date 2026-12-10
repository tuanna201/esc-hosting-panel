using MySqlConnector;

namespace Esc.Panel.Data;

internal static class MariaDbAgentQuarantine
{
    // Table/column names are fixed code constants, never request input.
    private sealed record Queue(string Table, string Id, string Join, string Server, string Active, string? Error);
    private static readonly Queue[] Queues = [
        new("provisioning_jobs","job_id","","q.server_id","q.state='leased'",null),
        new("website_operations","operation_id","JOIN hosting_websites w ON w.site_id=q.site_id","w.server_id","q.state='leased'",null),
        new("website_file_operations","operation_id","JOIN hosting_websites w ON w.site_id=q.site_id","w.server_id","q.state='leased'","error_code"),
        new("database_operations","operation_id","JOIN website_databases d ON d.database_id=q.database_id","d.server_id","q.state='leased'","error_code"),
        new("hosting_backup_operations","operation_id","JOIN hosting_backup_sets b ON b.backup_id=q.backup_id JOIN hosting_websites w ON w.site_id=b.site_id","w.server_id","q.state='leased'","error_code"),
        new("website_github_deploy_jobs","job_id","JOIN hosting_websites w ON w.site_id=q.site_id","w.server_id","q.state='leased'","error_code"),
        new("website_retention_verifications","verification_id","JOIN hosting_websites w ON w.site_id=q.site_id","w.server_id","q.state='leased'","error_code"),
        new("website_ssl_orders","order_id","JOIN hosting_websites w ON w.site_id=q.site_id","w.server_id","q.state IN ('validating','finalizing','installing')","last_error_code")
    ];

    internal static async Task<int> QuarantineAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor,
        string? serverId, bool expiredOnly, CancellationToken token)
    {
        var count=0;
        foreach(var queue in Queues)
        {
            var ids=new List<string>();
            await using(var select=conn.CreateCommand())
            {
                select.Transaction=tx;
                select.CommandText=$"SELECT q.{queue.Id} FROM {queue.Table} q {queue.Join} WHERE {queue.Active}"
                    +(serverId is null?"":$" AND {queue.Server}=@server")
                    +(expiredOnly?" AND (q.lease_until_utc IS NULL OR q.lease_until_utc<=UTC_TIMESTAMP(6))":"")
                    +$" ORDER BY q.{queue.Id}"+(expiredOnly?" LIMIT 100":"")+" FOR UPDATE"+(expiredOnly?" SKIP LOCKED":"");
                if(serverId is not null)select.Parameters.AddWithValue("@server",serverId);
                await using var r=await select.ExecuteReaderAsync(token);while(await r.ReadAsync(token))ids.Add(r.GetString(0));
            }
            foreach(var id in ids)
            {
                await using var update=conn.CreateCommand();update.Transaction=tx;
                update.CommandText=$"UPDATE {queue.Table} SET state='needsAttention',lease_token=NULL,lease_until_utc=NULL"
                    +(queue.Error is null?"":$",{queue.Error}=@error")+$" WHERE {queue.Id}=@id";
                update.Parameters.AddWithValue("@id",id);
                if(queue.Error is not null)update.Parameters.AddWithValue("@error",expiredOnly?"lease-expired":"agent-identity-changed");
                await update.ExecuteNonQueryAsync(token);
                // Parent states must stop reporting running/queued after their worker loses authority.
                if(queue.Table=="database_operations")
                {
                    await using var parent=conn.CreateCommand();parent.Transaction=tx;
                    parent.CommandText="UPDATE website_databases d JOIN database_operations o ON o.database_id=d.database_id SET d.state='needsAttention',d.updated_utc=UTC_TIMESTAMP(6) WHERE o.operation_id=@id";
                    parent.Parameters.AddWithValue("@id",id);await parent.ExecuteNonQueryAsync(token);
                }
                if(queue.Table=="hosting_backup_operations")
                {
                    await using var parent=conn.CreateCommand();parent.Transaction=tx;
                    parent.CommandText="UPDATE hosting_backup_sets b JOIN hosting_backup_operations o ON o.backup_id=b.backup_id SET b.state='needsAttention' WHERE o.operation_id=@id AND o.operation_kind IN ('create','cleanup')";
                    parent.Parameters.AddWithValue("@id",id);await parent.ExecuteNonQueryAsync(token);
                    await using var export=conn.CreateCommand();export.Transaction=tx;
                    export.CommandText="UPDATE hosting_backup_exports SET state='needsAttention',error_code=@error WHERE operation_id=@id";
                    export.Parameters.AddWithValue("@id",id);export.Parameters.AddWithValue("@error",expiredOnly?"lease-expired":"agent-identity-changed");await export.ExecuteNonQueryAsync(token);
                }
                await using var audit=conn.CreateCommand();audit.Transaction=tx;
                audit.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@event,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@id)";
                audit.Parameters.AddWithValue("@event",Guid.NewGuid().ToString("D"));audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
                audit.Parameters.AddWithValue("@action",expiredOnly?"agent.lease.expired":"agent.lease.revoked");audit.Parameters.AddWithValue("@target",queue.Table+":"+id);audit.Parameters.AddWithValue("@id",id);
                await audit.ExecuteNonQueryAsync(token);count++;
            }
        }
        return count;
    }
}
