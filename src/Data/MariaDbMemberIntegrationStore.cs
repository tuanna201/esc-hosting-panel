using System.Security.Cryptography;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record MemberProductMapping(string ProductId,Guid PlanId,string PlanCode,string PlanName,bool Enabled,DateTime UpdatedUtc);
public sealed record MemberServiceSync(
    string EventId,
    string ServiceId,
    string ProductId,
    string TenantId,
    string DisplayName,
    string DesiredState,
    string? ServerId,
    string? SiteName,
    string? Hostname,
    int Port);
public sealed record MemberSyncResult(Guid SubscriptionId,string Status,bool ExistingEvent);
public sealed class MemberEventConflictException() : Exception("Member event identifier is already bound to a different payload.");

public sealed class MariaDbMemberIntegrationStore(string connectionString)
{
    public async Task<IReadOnlyList<MemberProductMapping>?> ListMappingsAsync(Guid accountId,Guid sessionId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT m.product_id,m.plan_id,p.plan_code,p.display_name,m.enabled,m.updated_utc
FROM member_product_plan_map m JOIN hosting_service_plans p ON p.plan_id=m.plan_id ORDER BY m.product_id";
        var result=new List<MemberProductMapping>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))result.Add(new(r.GetString(0),Guid.Parse(r.GetString(1)),r.GetString(2),r.GetString(3),r.GetBoolean(4),DateTime.SpecifyKind(r.GetDateTime(5),DateTimeKind.Utc)));
        await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> UpsertMappingAsync(Guid accountId,Guid sessionId,string? productId,Guid planId,bool enabled,CancellationToken token=default)
    {
        if(!ValidId(productId,64)||planId==Guid.Empty)throw new ArgumentException("Invalid member product mapping.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using(var plan=conn.CreateCommand()){plan.Transaction=tx;plan.CommandText="SELECT plan_id FROM hosting_service_plans WHERE plan_id=@plan FOR UPDATE";plan.Parameters.AddWithValue("@plan",planId.ToString("D"));if(await plan.ExecuteScalarAsync(token) is null)return AccountStateResult.NotFound;}
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO member_product_plan_map(product_id,plan_id,enabled,updated_by,updated_utc)
VALUES(@product,@plan,@enabled,@actor,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE plan_id=VALUES(plan_id),enabled=VALUES(enabled),updated_by=VALUES(updated_by),updated_utc=UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@product",productId);cmd.Parameters.AddWithValue("@plan",planId.ToString("D"));cmd.Parameters.AddWithValue("@enabled",enabled);cmd.Parameters.AddWithValue("@actor",accountId.ToString("D"));await cmd.ExecuteNonQueryAsync(token);
        await AuditAsync(conn,tx,accountId.ToString("D"),"member.product-map.update",productId!,Guid.NewGuid(),token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<MemberSyncResult?> SyncServiceAsync(MemberServiceSync request,ReadOnlyMemory<byte> requestHash,CancellationToken token=default)
    {
        ValidateSync(request);
        if(requestHash.Length!=32)throw new ArgumentException("Invalid member request hash.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);

        await using(var existingEvent=conn.CreateCommand())
        {
            existingEvent.Transaction=tx;
            existingEvent.CommandText="SELECT request_sha256,subscription_id,outcome FROM member_sync_events WHERE event_id=@event FOR UPDATE";
            existingEvent.Parameters.AddWithValue("@event",request.EventId);
            await using var r=await existingEvent.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                var stored=(byte[])r.GetValue(0);
                if(stored.Length!=32||!CryptographicOperations.FixedTimeEquals(stored,requestHash.Span))throw new MemberEventConflictException();
                if(!r.IsDBNull(1)&&r.GetString(2)=="success")
                {
                    var existingSubscriptionId=Guid.Parse(r.GetString(1));
                    await r.DisposeAsync();
                    await using var state=conn.CreateCommand();state.Transaction=tx;state.CommandText="SELECT status FROM hosting_subscriptions WHERE subscription_id=@id";state.Parameters.AddWithValue("@id",existingSubscriptionId.ToString("D"));var status=await state.ExecuteScalarAsync(token) as string??"unknown";
                    await tx.CommitAsync(token);return new(existingSubscriptionId,status,true);
                }
                throw new MemberEventConflictException();
            }
        }

        await using(var tenant=conn.CreateCommand()){tenant.Transaction=tx;tenant.CommandText="SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";tenant.Parameters.AddWithValue("@tenant",request.TenantId);if(await tenant.ExecuteScalarAsync(token) is null)return null;}

        Guid planId;
        await using(var mapping=conn.CreateCommand())
        {
            mapping.Transaction=tx;mapping.CommandText=@"SELECT m.plan_id FROM member_product_plan_map m
JOIN hosting_service_plans p ON p.plan_id=m.plan_id AND p.enabled=1
WHERE m.product_id=@product AND m.enabled=1 FOR UPDATE";mapping.Parameters.AddWithValue("@product",request.ProductId);
            var value=await mapping.ExecuteScalarAsync(token) as string;if(value is null)return null;planId=Guid.Parse(value);
        }

        await using(var insertEvent=conn.CreateCommand())
        {
            insertEvent.Transaction=tx;insertEvent.CommandText=@"INSERT INTO member_sync_events(event_id,service_id,tenant_id,product_id,request_sha256,desired_state,received_utc,outcome)
VALUES(@event,@service,@tenant,@product,@hash,@state,UTC_TIMESTAMP(6),'processing')";
            insertEvent.Parameters.AddWithValue("@event",request.EventId);insertEvent.Parameters.AddWithValue("@service",request.ServiceId);insertEvent.Parameters.AddWithValue("@tenant",request.TenantId);insertEvent.Parameters.AddWithValue("@product",request.ProductId);insertEvent.Parameters.AddWithValue("@hash",requestHash.ToArray());insertEvent.Parameters.AddWithValue("@state",request.DesiredState);await insertEvent.ExecuteNonQueryAsync(token);
        }

        Guid subscriptionId;string? current=null;
        await using(var subscription=conn.CreateCommand())
        {
            subscription.Transaction=tx;subscription.CommandText=@"SELECT subscription_id,tenant_id,status,quota_state FROM hosting_subscriptions
WHERE external_source='member.esc.vn' AND external_service_id=@service FOR UPDATE";subscription.Parameters.AddWithValue("@service",request.ServiceId);
            await using var r=await subscription.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                if(!string.Equals(r.GetString(1),request.TenantId,StringComparison.Ordinal))throw new MemberEventConflictException();
                subscriptionId=Guid.Parse(r.GetString(0));current=r.GetString(2);
                if(request.DesiredState=="active"&&r.GetString(3)!="normal")throw new InvalidOperationException("Subscription quota hold.");
            }
            else subscriptionId=Guid.NewGuid();
        }

        if(current is null)
        {
            await using var create=conn.CreateCommand();create.Transaction=tx;create.CommandText=@"INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,status,external_source,external_service_id,starts_utc,ends_utc,created_utc,updated_utc)
VALUES(@id,@tenant,@plan,@name,@state,'member.esc.vn',@service,UTC_TIMESTAMP(6),NULL,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            create.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));create.Parameters.AddWithValue("@tenant",request.TenantId);create.Parameters.AddWithValue("@plan",planId.ToString("D"));create.Parameters.AddWithValue("@name",request.DisplayName);create.Parameters.AddWithValue("@state",request.DesiredState);create.Parameters.AddWithValue("@service",request.ServiceId);await create.ExecuteNonQueryAsync(token);
        }
        else
        {
            if(current=="cancelled"&&request.DesiredState!="cancelled")throw new MemberEventConflictException();
            if(current!=request.DesiredState)
            {
                var lifecycle=await ApplyLifecycleAsync(conn,tx,subscriptionId,current,request.DesiredState,token);
                if(!lifecycle)throw new InvalidOperationException("Subscription lifecycle is busy.");
            }
            await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText=@"UPDATE hosting_subscriptions SET plan_id=@plan,display_name=@name,status=@state,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@id";
            update.Parameters.AddWithValue("@plan",planId.ToString("D"));update.Parameters.AddWithValue("@name",request.DisplayName);update.Parameters.AddWithValue("@state",request.DesiredState);update.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));await update.ExecuteNonQueryAsync(token);
        }

        await using(var finish=conn.CreateCommand())
        {
            finish.Transaction=tx;finish.CommandText="UPDATE member_sync_events SET subscription_id=@subscription,processed_utc=UTC_TIMESTAMP(6),outcome='success',error_code=NULL WHERE event_id=@event";
            finish.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));finish.Parameters.AddWithValue("@event",request.EventId);await finish.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn,tx,"member.esc.vn","member.service.sync."+request.DesiredState,subscriptionId.ToString("D"),subscriptionId,token);
        await tx.CommitAsync(token);return new(subscriptionId,request.DesiredState,false);
    }

    private static async Task<bool> ApplyLifecycleAsync(MySqlConnection conn,MySqlTransaction tx,Guid subscriptionId,string current,string desired,CancellationToken token)
    {
        var stopping=desired is "suspended" or "cancelled";
        if(stopping)
        {
            await using var leased=conn.CreateCommand();leased.Transaction=tx;leased.CommandText="SELECT COUNT(*) FROM provisioning_jobs WHERE subscription_id=@subscription AND state='leased'";leased.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));if(Convert.ToInt64(await leased.ExecuteScalarAsync(token))!=0)return false;
        }

        var sites=new List<Guid>();
        await using(var site=conn.CreateCommand()){site.Transaction=tx;site.CommandText=@"SELECT w.site_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded' WHERE w.subscription_id=@subscription ORDER BY w.site_id FOR UPDATE";site.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));await using var r=await site.ExecuteReaderAsync(token);while(await r.ReadAsync(token))sites.Add(Guid.Parse(r.GetString(0)));}

        if(sites.Count>0)
        {
            await using var active=conn.CreateCommand();active.Transaction=tx;active.CommandText=@"SELECT COUNT(*) FROM website_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@subscription AND o.state IN('queued','leased','needsAttention')";active.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));if(Convert.ToInt64(await active.ExecuteScalarAsync(token))!=0)return false;
        }

        if(stopping)
        {
            await using var queued=conn.CreateCommand();queued.Transaction=tx;queued.CommandText="UPDATE provisioning_jobs SET state='needsAttention' WHERE subscription_id=@subscription AND state='queued'";queued.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));await queued.ExecuteNonQueryAsync(token);
        }

        var correlation=Guid.NewGuid();var operationKind=stopping?"stop":"start";
        foreach(var siteId in sites)
        {
            var operationId=Guid.NewGuid();await using var op=conn.CreateCommand();op.Transaction=tx;op.CommandText=@"INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,operation_reason,state,idempotency_key,created_utc)
VALUES(@id,@site,'member.esc.vn',@kind,'subscription','queued',@key,UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@id",operationId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));op.Parameters.AddWithValue("@kind",operationKind);op.Parameters.AddWithValue("@key","member-"+correlation.ToString("N")+"-"+siteId.ToString("N"));await op.ExecuteNonQueryAsync(token);
            await AuditAsync(conn,tx,"member.esc.vn","member.subscription.website."+operationKind,siteId.ToString("D"),correlation,token);
        }
        return true;
    }

    private static void ValidateSync(MemberServiceSync x)
    {
        if(!ValidId(x.EventId,128)||!ValidId(x.ServiceId,128)||!ValidId(x.ProductId,64)||!ValidId(x.TenantId,128)||
           string.IsNullOrWhiteSpace(x.DisplayName)||x.DisplayName.Length>128||x.DesiredState is not("active" or "suspended" or "cancelled")||
           !ValidOptionalId(x.ServerId,128)||!ValidOptionalSiteName(x.SiteName)||!ValidOptionalHostname(x.Hostname)||x.Port is <1 or >65535)
            throw new ArgumentException("Invalid member service sync.");
        var provisioningFields=new[]{x.ServerId,x.SiteName,x.Hostname};
        if(provisioningFields.Any(v=>v is not null)&&provisioningFields.Any(v=>string.IsNullOrWhiteSpace(v)))throw new ArgumentException("Incomplete member website provisioning data.");
    }

    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,CancellationToken token)
    {
        await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",account.ToString("D"));s.Parameters.AddWithValue("@s",session.ToString("D"));if(await s.ExecuteScalarAsync(token) is null)return false;
        await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE";a.Parameters.AddWithValue("@a",account.ToString("D"));return await a.ExecuteScalarAsync(token) is not null;
    }
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,string actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor);a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static bool ValidId(string? value,int max)=>value is {Length:>0}&&value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidOptionalId(string? value,int max)=>value is null||(value.Length>0&&value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'));
    private static bool ValidOptionalSiteName(string? value)=>value is null||(value.Length is >=1 and <=63&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_'));
    private static bool ValidOptionalHostname(string? value)
    {
        if(value is null)return true;
        if(value.Length is <1 or >253||value.StartsWith('.')||value.EndsWith('.')||value.Any(char.IsControl))return false;
        var labels=value.Split('.');return labels.Length>=2&&labels.All(x=>x.Length is >=1 and <=63&&!x.StartsWith('-')&&!x.EndsWith('-')&&x.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'));
    }
}
