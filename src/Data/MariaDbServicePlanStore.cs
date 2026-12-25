using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ServicePlanSummary(
    Guid PlanId,string PlanCode,string DisplayName,bool Enabled,int MaxWebsites,int MaxDomainsPerSite,int MaxDatabasesPerSite,
    int MaxBackupSetsPerSite,int MaxScheduledTasksPerSite,int MaxTransferAccountsPerSite,int DiskQuotaMb,int BandwidthQuotaMbMonth,
    int DatabaseQuotaMb,int BackupRetentionDays,int CpuLimitPercent,int PrivateMemoryMb,bool AllowPhp,bool AllowAspnet,bool AllowSsl,DateTime UpdatedUtc,long? ActiveSubscriptions);

public sealed record SubscriptionSummary(
    Guid SubscriptionId,string TenantId,Guid PlanId,string PlanCode,string PlanName,string DisplayName,string Status,
    string? ExternalSource,string? ExternalServiceId,DateTime StartsUtc,DateTime? EndsUtc,int WebsiteCount,
    string QuotaState="normal",string? ServerId=null,string? RemovalState=null);

public sealed record AdminSubscriptionRow(Guid SubscriptionId, string TenantId, string CustomerName,
    string DisplayName, string PlanCode, string PlanName, string Status, string QuotaState,
    DateTime CreatedUtc, DateTime? EndsUtc, string? ServerId, string? RemovalState = null);
public sealed record AdminSubscriptionFilter(string Name="",Guid? PlanId=null,string Usage="",string Removal="",string Provider="",string Subscriber="");
public sealed record AdminSubscriptionPage(IReadOnlyList<AdminSubscriptionRow> Items, long Total);

public sealed record SubscriptionUsageSummary(
    Guid SubscriptionId,string PlanCode,string PlanName,int WebsiteCount,int MaxWebsites,int DatabaseCount,int BackupCount,
    ulong DiskBytes,int DiskQuotaMb,ulong BandwidthMonthBytes,int BandwidthQuotaMbMonth,bool DiskExceeded,bool BandwidthExceeded,DateTime? MeasuredUtc,
    string QuotaState="normal",string? ServerId=null,string? FsrmStatus=null,bool FsrmHardLimit=false,int? FsrmConfiguredQuotaMb=null,DateTime? FsrmReportedUtc=null,
    int MaxDomainsPerSite=0,int MaxDatabasesPerSite=0,int MaxBackupSetsPerSite=0,int MaxScheduledTasksPerSite=0,int MaxTransferAccountsPerSite=0,int DatabaseQuotaMb=0);

public sealed record PlanLimitViolation(string Resource,long Used,long Limit);
public sealed record SubscriptionPlanChangeResult(Guid SubscriptionId,string Outcome,string? FromPlanCode,string? ToPlanCode,IReadOnlyList<PlanLimitViolation> Violations);

public sealed class MariaDbServicePlanStore(string connectionString)
{
    public async Task<IReadOnlyList<ServicePlanSummary>?> ListPlansAsync(Guid accountId,Guid sessionId,bool adminOnly,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(adminOnly){if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;}
        else if(!await AuthorizeSessionAsync(conn,tx,accountId,sessionId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        var count = adminOnly ? @"(SELECT COUNT(*) FROM hosting_subscriptions s
            WHERE s.plan_id=p.plan_id AND s.status='active' AND s.starts_utc<=UTC_TIMESTAMP(6)
            AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6)))" : "NULL";
        cmd.CommandText=$@"SELECT plan_id,plan_code,display_name,enabled,max_websites,max_domains_per_site,
            max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,
            disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,
            private_memory_mb,allow_php,allow_aspnet,allow_ssl,updated_utc,{count}
            FROM hosting_service_plans p {(adminOnly?"":"WHERE enabled=1")} ORDER BY plan_code";
        var result=new List<ServicePlanSummary>();await using var r=await cmd.ExecuteReaderAsync(token);
        while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),r.GetBoolean(3),r.GetUInt16(4),r.GetUInt16(5),r.GetUInt16(6),r.GetUInt16(7),r.GetUInt16(8),r.GetUInt16(9),checked((int)r.GetUInt32(10)),checked((int)r.GetUInt32(11)),checked((int)r.GetUInt32(12)),r.GetUInt16(13),r.GetByte(14),checked((int)r.GetUInt32(15)),r.GetBoolean(16),r.GetBoolean(17),r.GetBoolean(18),DateTime.SpecifyKind(r.GetDateTime(19),DateTimeKind.Utc),r.IsDBNull(20)?null:r.GetInt64(20)));
        await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<(AccountStateResult Result,Guid PlanId)> CreatePlanAsync(Guid accountId,Guid sessionId,string? code,string? name,ServicePlanLimits limits,CancellationToken token=default)
    {
        ValidatePlan(code,name,limits);
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return(AccountStateResult.Forbidden,Guid.Empty);
        var id=Guid.NewGuid();
        await InsertOrUpdatePlanAsync(conn,tx,id,code!,name!,limits,true,false,token);
        await AuditAsync(conn,tx,accountId,"hosting.plan.create",id.ToString("D"),id,token);await tx.CommitAsync(token);return(AccountStateResult.Success,id);
    }

    public async Task<AccountStateResult> UpdatePlanAsync(Guid accountId,Guid sessionId,Guid planId,string? code,string? name,ServicePlanLimits limits,bool enabled,CancellationToken token=default)
    {
        if(planId==Guid.Empty)throw new ArgumentException("Invalid plan.");ValidatePlan(code,name,limits);
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using(var exists=conn.CreateCommand()){exists.Transaction=tx;exists.CommandText="SELECT plan_id FROM hosting_service_plans WHERE plan_id=@id FOR UPDATE";exists.Parameters.AddWithValue("@id",planId.ToString("D"));if(await exists.ExecuteScalarAsync(token) is null)return AccountStateResult.NotFound;}
        if(!enabled)
        {
            await using var active=conn.CreateCommand();active.Transaction=tx;
            active.CommandText="SELECT COUNT(*) FROM hosting_subscriptions WHERE plan_id=@plan AND status='active' AND starts_utc<=UTC_TIMESTAMP(6) AND (ends_utc IS NULL OR ends_utc>UTC_TIMESTAMP(6))";
            active.Parameters.AddWithValue("@plan",planId.ToString("D"));
            if(Convert.ToInt64(await active.ExecuteScalarAsync(token))!=0)return AccountStateResult.Conflict;
        }
        await InsertOrUpdatePlanAsync(conn,tx,planId,code!,name!,limits,enabled,true,token);
        await AuditAsync(conn,tx,accountId,"hosting.plan.update",planId.ToString("D"),planId,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AdminSubscriptionPage?> ListAdminSubscriptionsAsync(Guid actorId, Guid sessionId,
        string search, string status, int offset, int size, CancellationToken token, AdminSubscriptionFilter? extra = null)
    {
        extra ??= new();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return null;

        const string effectiveStatus = "CASE WHEN s.status='active' AND s.ends_utc<=UTC_TIMESTAMP(6) THEN 'expired' ELSE s.status END";
        const string from = """
            FROM hosting_subscriptions s
            JOIN panel_tenants t ON t.tenant_id=s.tenant_id
            JOIN hosting_service_plans p ON p.plan_id=s.plan_id
            WHERE s.removed_utc IS NULL AND (@search='' OR LOCATE(LOWER(@search),LOWER(s.display_name))>0
                OR LOCATE(LOWER(@search),LOWER(t.display_name))>0
                OR LOCATE(LOWER(@search),LOWER(CONVERT(t.tenant_id USING utf8mb4)))>0
                OR LOCATE(LOWER(@search),LOWER(p.display_name))>0
                OR LOCATE(LOWER(@search),LOWER(CONVERT(p.plan_code USING utf8mb4)))>0)
            AND (@status='' OR @status =
            """;
        var filter = from + " " + effectiveStatus + ")" + """
            AND (@name='' OR LOCATE(LOWER(@name),LOWER(s.display_name))>0)
            AND (@plan='' OR s.plan_id=@plan)
            AND (@usage='' OR (@usage='over' AND s.quota_state<>'normal') OR (@usage='within' AND s.quota_state='normal'))
            AND (@removal='' OR (@removal='removing' AND s.removal_state IS NOT NULL) OR (@removal='none' AND s.removal_state IS NULL))
            AND (@subscriber='' OR LOCATE(LOWER(@subscriber),LOWER(t.display_name))>0
                OR LOCATE(LOWER(@subscriber),LOWER(CONVERT(t.tenant_id USING utf8mb4)))>0)
            AND (@provider='' OR EXISTS(SELECT 1 FROM account_tenants rm JOIN panel_accounts ra ON ra.account_id=rm.account_id
                WHERE rm.tenant_id=s.tenant_id AND ra.role_name='Reseller'
                AND LOCATE(LOWER(@provider),LOWER(CONVERT(ra.username USING utf8mb4)))>0))
            """;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@search", search);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@name", extra.Name);
        cmd.Parameters.AddWithValue("@plan", extra.PlanId?.ToString("D") ?? "");
        cmd.Parameters.AddWithValue("@usage", extra.Usage);
        cmd.Parameters.AddWithValue("@removal", extra.Removal);
        cmd.Parameters.AddWithValue("@subscriber", extra.Subscriber);
        cmd.Parameters.AddWithValue("@provider", extra.Provider);
        cmd.CommandText = "SELECT COUNT(*) " + filter;
        var total = Convert.ToInt64(await cmd.ExecuteScalarAsync(token));

        cmd.Parameters.AddWithValue("@size", size);
        cmd.Parameters.AddWithValue("@offset", offset);
        cmd.CommandText = """
            SELECT s.subscription_id,s.tenant_id,t.display_name,s.display_name,p.plan_code,p.display_name,
                   s.quota_state,s.created_utc,s.ends_utc,s.server_id,s.removal_state,
            """ + " " + effectiveStatus + " " + filter + " ORDER BY s.created_utc DESC,s.subscription_id LIMIT @size OFFSET @offset";
        var rows = new List<AdminSubscriptionRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(11), reader.GetString(6),
                    DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                    reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10)));
        await tx.CommitAsync(token);
        return new(rows, total);
    }

    public async Task<IReadOnlyList<SubscriptionSummary>?> ListSubscriptionsAsync(Guid accountId,Guid sessionId,string tenantId,CancellationToken token=default)
    {
        if(!ValidId(tenantId))throw new ArgumentException("Invalid tenant.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeTenantAsync(conn,tx,accountId,sessionId,tenantId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT s.subscription_id,s.tenant_id,s.plan_id,p.plan_code,p.display_name,s.display_name,s.status,s.external_source,s.external_service_id,s.starts_utc,s.ends_utc,
(SELECT COUNT(*) FROM hosting_websites w WHERE w.subscription_id=s.subscription_id),s.quota_state,s.server_id,s.removal_state
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE s.tenant_id=@tenant AND s.removed_utc IS NULL ORDER BY s.created_utc DESC";cmd.Parameters.AddWithValue("@tenant",tenantId);
        var result=new List<SubscriptionSummary>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),Guid.Parse(r.GetString(2)),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.IsDBNull(8)?null:r.GetString(8),DateTime.SpecifyKind(r.GetDateTime(9),DateTimeKind.Utc),r.IsDBNull(10)?null:DateTime.SpecifyKind(r.GetDateTime(10),DateTimeKind.Utc),Convert.ToInt32(r.GetValue(11)),r.GetString(12),r.IsDBNull(13)?null:r.GetString(13),r.IsDBNull(14)?null:r.GetString(14)));
        await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<(AccountStateResult Result,Guid SubscriptionId)> CreateSubscriptionAsync(Guid accountId,Guid sessionId,string tenantId,Guid planId,string? displayName,string? externalSource,string? externalServiceId,DateTime? endsUtc,CancellationToken token=default)
    {
        if(!ValidId(tenantId)||planId==Guid.Empty||string.IsNullOrWhiteSpace(displayName)||displayName.Length>128||!ValidOptionalId(externalSource,32)||!ValidOptionalId(externalServiceId,128))throw new ArgumentException("Invalid subscription.");
        if(endsUtc is not null&&endsUtc<=DateTime.UtcNow)throw new ArgumentException("Invalid subscription end.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return(AccountStateResult.Forbidden,Guid.Empty);
        await using(var tenant=conn.CreateCommand()){tenant.Transaction=tx;tenant.CommandText="SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";tenant.Parameters.AddWithValue("@tenant",tenantId);if(await tenant.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,Guid.Empty);}
        await using(var plan=conn.CreateCommand()){plan.Transaction=tx;plan.CommandText="SELECT plan_id FROM hosting_service_plans WHERE plan_id=@plan AND enabled=1 FOR UPDATE";plan.Parameters.AddWithValue("@plan",planId.ToString("D"));if(await plan.ExecuteScalarAsync(token) is null)return(AccountStateResult.Conflict,Guid.Empty);}
        if(!await MariaDbResellerLimits.AllowsAsync(conn,tx,tenantId,ResellerResource.Subscriptions,null,token))return(AccountStateResult.Conflict,Guid.Empty);
        var id=Guid.NewGuid();await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,status,external_source,external_service_id,starts_utc,ends_utc,created_utc,updated_utc)
VALUES(@id,@tenant,@plan,@name,'active',@source,@service,UTC_TIMESTAMP(6),@ends,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";cmd.Parameters.AddWithValue("@id",id.ToString("D"));cmd.Parameters.AddWithValue("@tenant",tenantId);cmd.Parameters.AddWithValue("@plan",planId.ToString("D"));cmd.Parameters.AddWithValue("@name",displayName.Trim());cmd.Parameters.AddWithValue("@source",(object?)externalSource??DBNull.Value);cmd.Parameters.AddWithValue("@service",(object?)externalServiceId??DBNull.Value);cmd.Parameters.AddWithValue("@ends",(object?)endsUtc?.ToUniversalTime()??DBNull.Value);
        try{await cmd.ExecuteNonQueryAsync(token);}catch(MySqlException ex)when(ex.Number==1062){return(AccountStateResult.Conflict,Guid.Empty);}
        await AuditAsync(conn,tx,accountId,"hosting.subscription.create",id.ToString("D"),id,token);await tx.CommitAsync(token);return(AccountStateResult.Success,id);
    }

    public async Task<AccountStateResult> SetSubscriptionStatusAsync(Guid accountId,Guid sessionId,Guid subscriptionId,string? status,CancellationToken token=default)
    {
        if(subscriptionId==Guid.Empty||status is not("active" or "suspended" or "cancelled"))throw new ArgumentException("Invalid subscription status.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;

        string current;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;
            select.CommandText=@"SELECT s.status,
CASE WHEN p.enabled=1 AND s.quota_state='normal' AND s.starts_utc<=UTC_TIMESTAMP(6) AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6)) THEN 1 ELSE 0 END,s.removal_state
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE s.subscription_id=@id FOR UPDATE";
            select.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            await using var r=await select.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return AccountStateResult.NotFound;
            current=r.GetString(0);
            if(!r.IsDBNull(2))return AccountStateResult.Conflict; // being removed
            if(status=="active"&&!r.GetBoolean(1))return AccountStateResult.Conflict;
        }
        if(current=="cancelled"&&status!="cancelled")return AccountStateResult.Conflict;
        if(current==status){await tx.CommitAsync(token);return AccountStateResult.Success;}

        var stopping=status is "suspended" or "cancelled";
        if(stopping)
        {
            await using var leased=conn.CreateCommand();leased.Transaction=tx;
            leased.CommandText="SELECT COUNT(*) FROM provisioning_jobs WHERE subscription_id=@subscription AND state='leased'";
            leased.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            if(Convert.ToInt64(await leased.ExecuteScalarAsync(token))!=0)return AccountStateResult.Conflict;
        }

        var sites=new List<Guid>();
        await using(var site=conn.CreateCommand())
        {
            site.Transaction=tx;
            site.CommandText=@"SELECT w.site_id
FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
WHERE w.subscription_id=@subscription
ORDER BY w.site_id
FOR UPDATE";
            site.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await using var r=await site.ExecuteReaderAsync(token);
            while(await r.ReadAsync(token))sites.Add(Guid.Parse(r.GetString(0)));
        }

        if(sites.Count>0)
        {
            await using var active=conn.CreateCommand();active.Transaction=tx;
            active.CommandText=@"SELECT COUNT(*)
FROM website_operations o
JOIN hosting_websites w ON w.site_id=o.site_id
WHERE w.subscription_id=@subscription AND o.state IN('queued','leased','needsAttention')";
            active.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            if(Convert.ToInt64(await active.ExecuteScalarAsync(token))!=0)return AccountStateResult.Conflict;
        }

        if(stopping)
        {
            await using var queued=conn.CreateCommand();queued.Transaction=tx;
            queued.CommandText=@"UPDATE provisioning_jobs
SET state='needsAttention'
WHERE subscription_id=@subscription AND state='queued'";
            queued.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));
            await queued.ExecuteNonQueryAsync(token);
        }

        await using(var update=conn.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText="UPDATE hosting_subscriptions SET status=@status,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@id";
            update.Parameters.AddWithValue("@status",status);
            update.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            if(await update.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.NotFound;
        }

        var correlation=Guid.NewGuid();
        var operationKind=stopping?"stop":"start";
        foreach(var siteId in sites)
        {
            var operationId=Guid.NewGuid();
            await using var op=conn.CreateCommand();op.Transaction=tx;
            op.CommandText=@"INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,operation_reason,state,idempotency_key,created_utc)
VALUES(@id,@site,@actor,@kind,'subscription','queued',@key,UTC_TIMESTAMP(6))";
            op.Parameters.AddWithValue("@id",operationId.ToString("D"));
            op.Parameters.AddWithValue("@site",siteId.ToString("D"));
            op.Parameters.AddWithValue("@actor",accountId.ToString("D"));
            op.Parameters.AddWithValue("@kind",operationKind);
            op.Parameters.AddWithValue("@key","subscription-"+correlation.ToString("N")+"-"+siteId.ToString("N"));
            await op.ExecuteNonQueryAsync(token);
            await AuditAsync(conn,tx,accountId,"hosting.subscription.website."+operationKind,siteId.ToString("D"),correlation,token);
        }

        await AuditAsync(conn,tx,accountId,"hosting.subscription.status."+status,subscriptionId.ToString("D"),correlation,token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    /// <summary>
    /// Moves each subscription to another enabled plan, one transaction per subscription. A plan whose limits are below
    /// the subscription's current usage is rejected ("belowUsage") with the offending resources. With dryRun nothing is written.
    /// Returns null when the caller is not an active administrator.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionPlanChangeResult>?> ChangeSubscriptionPlansAsync(Guid accountId,Guid sessionId,Guid planId,IReadOnlyList<Guid> subscriptionIds,bool dryRun,CancellationToken token=default)
    {
        if(planId==Guid.Empty||subscriptionIds.Count is 0 or >100||subscriptionIds.Any(x=>x==Guid.Empty))throw new ArgumentException("Invalid plan change.");
        var results=new List<SubscriptionPlanChangeResult>();var correlation=Guid.NewGuid();
        foreach(var id in subscriptionIds.Distinct())
        {
            var item=await ChangeOnePlanAsync(accountId,sessionId,planId,id,dryRun,correlation,token);
            if(item is null)return null;
            results.Add(item);
        }
        return results;
    }

    private async Task<SubscriptionPlanChangeResult?> ChangeOnePlanAsync(Guid accountId,Guid sessionId,Guid planId,Guid subscriptionId,bool dryRun,Guid correlation,CancellationToken token)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        SubscriptionPlanChangeResult Fail(string outcome,string? from=null,string? to=null,IReadOnlyList<PlanLimitViolation>? v=null)=>new(subscriptionId,outcome,from,to,v??[]);
        string toCode;int maxWebsites,diskMb,bandwidthMb,maxDatabases,maxBackups;
        await using(var plan=conn.CreateCommand())
        {
            plan.Transaction=tx;plan.CommandText="SELECT plan_code,max_websites,disk_quota_mb,bandwidth_quota_mb_month,max_databases_per_site,max_backup_sets_per_site FROM hosting_service_plans WHERE plan_id=@plan AND enabled=1 FOR UPDATE";
            plan.Parameters.AddWithValue("@plan",planId.ToString("D"));
            await using var r=await plan.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return Fail("planUnavailable");
            toCode=r.GetString(0);maxWebsites=r.GetUInt16(1);diskMb=checked((int)r.GetUInt32(2));bandwidthMb=checked((int)r.GetUInt32(3));maxDatabases=r.GetUInt16(4);maxBackups=r.GetUInt16(5);
        }
        string fromCode,status;Guid current;
        await using(var sub=conn.CreateCommand())
        {
            sub.Transaction=tx;sub.CommandText="SELECT s.plan_id,p.plan_code,s.status,s.removal_state FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id WHERE s.subscription_id=@id FOR UPDATE";
            sub.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            await using var r=await sub.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token))return Fail("notFound");
            current=Guid.Parse(r.GetString(0));fromCode=r.GetString(1);status=r.GetString(2);if(!r.IsDBNull(3))status="cancelled";
        }
        if(status=="cancelled")return Fail("conflict",fromCode,toCode);
        if(current==planId)return Fail("unchanged",fromCode,toCode);
        long sites,disk,bandwidth,databasesPerSite,backupsPerSite;
        await using(var use=conn.CreateCommand())
        {
            use.Transaction=tx;use.CommandText=@"SELECT
(SELECT COUNT(*) FROM hosting_websites w WHERE w.subscription_id=@id AND w.deprovisioned_utc IS NULL),
COALESCE((SELECT SUM(u.disk_bytes) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.subscription_id=@id),0),
COALESCE((SELECT SUM(CASE WHEN u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes ELSE 0 END) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.subscription_id=@id),0),
COALESCE((SELECT MAX(c) FROM (SELECT COUNT(*) c FROM website_databases d JOIN hosting_websites w ON w.site_id=d.site_id WHERE w.subscription_id=@id AND d.state<>'deleted' GROUP BY d.site_id) x),0),
COALESCE((SELECT MAX(c) FROM (SELECT COUNT(*) c FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id WHERE w.subscription_id=@id AND b.state<>'deleted' GROUP BY b.site_id) y),0)";
            use.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));
            await using var r=await use.ExecuteReaderAsync(token);await r.ReadAsync(token);
            sites=Convert.ToInt64(r.GetValue(0));disk=Convert.ToInt64(r.GetValue(1));bandwidth=Convert.ToInt64(r.GetValue(2));databasesPerSite=Convert.ToInt64(r.GetValue(3));backupsPerSite=Convert.ToInt64(r.GetValue(4));
        }
        var violations=new List<PlanLimitViolation>();
        if(sites>maxWebsites)violations.Add(new("websites",sites,maxWebsites));
        if(disk>=diskMb*1024L*1024L)violations.Add(new("diskMb",disk/(1024L*1024L),diskMb));
        if(bandwidth>=bandwidthMb*1024L*1024L)violations.Add(new("bandwidthMbMonth",bandwidth/(1024L*1024L),bandwidthMb));
        if(databasesPerSite>maxDatabases)violations.Add(new("databasesPerSite",databasesPerSite,maxDatabases));
        if(backupsPerSite>maxBackups)violations.Add(new("backupSetsPerSite",backupsPerSite,maxBackups));
        if(violations.Count>0)return Fail("belowUsage",fromCode,toCode,violations);
        if(dryRun)return Fail("wouldChange",fromCode,toCode);
        await using(var update=conn.CreateCommand())
        {
            update.Transaction=tx;update.CommandText="UPDATE hosting_subscriptions SET plan_id=@plan,updated_utc=UTC_TIMESTAMP(6) WHERE subscription_id=@id AND plan_id=@old";
            update.Parameters.AddWithValue("@plan",planId.ToString("D"));update.Parameters.AddWithValue("@id",subscriptionId.ToString("D"));update.Parameters.AddWithValue("@old",current.ToString("D"));
            if(await update.ExecuteNonQueryAsync(token)!=1)return Fail("conflict",fromCode,toCode);
        }
        await AuditAsync(conn,tx,accountId,"hosting.subscription.plan.change",subscriptionId.ToString("D"),correlation,token);
        await tx.CommitAsync(token);
        return Fail("changed",fromCode,toCode);
    }

    public async Task<SubscriptionUsageSummary?> GetUsageAsync(Guid accountId,Guid sessionId,string tenantId,Guid subscriptionId,CancellationToken token=default)
    {
        if(!ValidId(tenantId)||subscriptionId==Guid.Empty)throw new ArgumentException("Invalid subscription.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await AuthorizeTenantAsync(conn,tx,accountId,sessionId,tenantId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT s.subscription_id,p.plan_code,p.display_name,p.max_websites,p.disk_quota_mb,p.bandwidth_quota_mb_month,
(SELECT COUNT(*) FROM hosting_websites w WHERE w.subscription_id=s.subscription_id),
(SELECT COUNT(*) FROM website_databases d JOIN hosting_websites w ON w.site_id=d.site_id WHERE w.subscription_id=s.subscription_id AND d.state<>'deleted'),
(SELECT COUNT(*) FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id WHERE w.subscription_id=s.subscription_id AND b.state<>'deleted'),
COALESCE((SELECT SUM(u.disk_bytes) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.subscription_id=s.subscription_id),0),
COALESCE((SELECT SUM(CASE WHEN u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes ELSE 0 END) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.subscription_id=s.subscription_id),0),
(SELECT MAX(u.measured_utc) FROM website_resource_usage u JOIN hosting_websites w ON w.site_id=u.site_id WHERE w.subscription_id=s.subscription_id),
s.quota_state,s.server_id,f.status,f.hard_limit,f.configured_quota_mb,f.reported_utc,
p.max_domains_per_site,p.max_databases_per_site,p.max_backup_sets_per_site,p.max_scheduled_tasks_per_site,p.max_transfer_accounts_per_site,p.database_quota_mb
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id
LEFT JOIN subscription_fsrm_state f ON f.subscription_id=s.subscription_id
WHERE s.subscription_id=@subscription AND s.tenant_id=@tenant";
        cmd.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));cmd.Parameters.AddWithValue("@tenant",tenantId);await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;
        var disk=Convert.ToUInt64(r.GetValue(9));var diskQuota=checked((int)r.GetUInt32(4));var bandwidth=Convert.ToUInt64(r.GetValue(10));var bandwidthQuota=checked((int)r.GetUInt32(5));
        var result=new SubscriptionUsageSummary(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),Convert.ToInt32(r.GetValue(6)),r.GetUInt16(3),Convert.ToInt32(r.GetValue(7)),Convert.ToInt32(r.GetValue(8)),disk,diskQuota,bandwidth,bandwidthQuota,
            disk>=checked((ulong)diskQuota*1024UL*1024UL),bandwidth>=checked((ulong)bandwidthQuota*1024UL*1024UL),r.IsDBNull(11)?null:DateTime.SpecifyKind(r.GetDateTime(11),DateTimeKind.Utc),
            r.GetString(12),r.IsDBNull(13)?null:r.GetString(13),r.IsDBNull(14)?null:r.GetString(14),!r.IsDBNull(15)&&r.GetBoolean(15),r.IsDBNull(16)?null:checked((int)r.GetUInt32(16)),r.IsDBNull(17)?null:DateTime.SpecifyKind(r.GetDateTime(17),DateTimeKind.Utc),
            Convert.ToInt32(r.GetValue(18)),Convert.ToInt32(r.GetValue(19)),Convert.ToInt32(r.GetValue(20)),Convert.ToInt32(r.GetValue(21)),Convert.ToInt32(r.GetValue(22)),Convert.ToInt32(r.GetValue(23)));await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    private static async Task InsertOrUpdatePlanAsync(MySqlConnection conn,MySqlTransaction tx,Guid id,string code,string name,ServicePlanLimits x,bool enabled,bool update,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=update?@"UPDATE hosting_service_plans SET plan_code=@code,display_name=@name,enabled=@enabled,max_websites=@websites,max_domains_per_site=@domains,max_databases_per_site=@databases,max_backup_sets_per_site=@backups,max_scheduled_tasks_per_site=@tasks,max_transfer_accounts_per_site=@transfer,disk_quota_mb=@disk,bandwidth_quota_mb_month=@bandwidth,database_quota_mb=@dbquota,backup_retention_days=@retention,cpu_limit_percent=@cpu,private_memory_mb=@memory,allow_php=@php,allow_aspnet=@aspnet,allow_ssl=@ssl,updated_utc=UTC_TIMESTAMP(6) WHERE plan_id=@id":@"INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,enabled,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,allow_php,allow_aspnet,allow_ssl,created_utc,updated_utc) VALUES(@id,@code,@name,@enabled,@websites,@domains,@databases,@backups,@tasks,@transfer,@disk,@bandwidth,@dbquota,@retention,@cpu,@memory,@php,@aspnet,@ssl,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@id",id.ToString("D"));cmd.Parameters.AddWithValue("@code",code);cmd.Parameters.AddWithValue("@name",name);cmd.Parameters.AddWithValue("@enabled",enabled);cmd.Parameters.AddWithValue("@websites",x.MaxWebsites);cmd.Parameters.AddWithValue("@domains",x.MaxDomainsPerSite);cmd.Parameters.AddWithValue("@databases",x.MaxDatabasesPerSite);cmd.Parameters.AddWithValue("@backups",x.MaxBackupSetsPerSite);cmd.Parameters.AddWithValue("@tasks",x.MaxScheduledTasksPerSite);cmd.Parameters.AddWithValue("@transfer",x.MaxTransferAccountsPerSite);cmd.Parameters.AddWithValue("@disk",x.DiskQuotaMb);cmd.Parameters.AddWithValue("@bandwidth",x.BandwidthQuotaMbMonth);cmd.Parameters.AddWithValue("@dbquota",x.DatabaseQuotaMb);cmd.Parameters.AddWithValue("@retention",x.BackupRetentionDays);cmd.Parameters.AddWithValue("@cpu",x.CpuLimitPercent);cmd.Parameters.AddWithValue("@memory",x.PrivateMemoryMb);cmd.Parameters.AddWithValue("@php",x.AllowPhp);cmd.Parameters.AddWithValue("@aspnet",x.AllowAspnet);cmd.Parameters.AddWithValue("@ssl",x.AllowSsl);
        try{await cmd.ExecuteNonQueryAsync(token);}catch(MySqlException ex)when(ex.Number==1062){throw new InvalidOperationException("Plan code already exists.",ex);}
    }

    private static void ValidatePlan(string? code,string? name,ServicePlanLimits x)
    {
        if(!ValidId(code)||code!.Length>64||string.IsNullOrWhiteSpace(name)||name.Length>128||x.MaxWebsites is <1 or >1000||x.MaxDomainsPerSite is <1 or >1000||x.MaxDatabasesPerSite is <0 or >1000||x.MaxBackupSetsPerSite is <0 or >1000||x.MaxScheduledTasksPerSite is <0 or >1000||x.MaxTransferAccountsPerSite is <0 or >1000||x.DiskQuotaMb is <128 or >10485760||x.BandwidthQuotaMbMonth is <128 or >104857600||x.DatabaseQuotaMb is <64 or >1048576||x.BackupRetentionDays is <1 or >365||x.CpuLimitPercent is <0 or >100||(x.PrivateMemoryMb!=0&&x.PrivateMemoryMb is <128 or >1048576))throw new ArgumentException("Invalid service plan.");
    }
    private static async Task<bool> AuthorizeSessionAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,CancellationToken token){await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",account.ToString("D"));s.Parameters.AddWithValue("@s",session.ToString("D"));return await s.ExecuteScalarAsync(token) is not null;}
    private static async Task<string?> ReadEnabledRoleAsync(MySqlConnection conn, MySqlTransaction tx,
        Guid accountId, CancellationToken token)
    {
        // Website, job, and account operations take the account lock before the session lock.
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        command.Parameters.AddWithValue("@account", accountId.ToString("D"));
        return await command.ExecuteScalarAsync(token) as string;
    }

    private static async Task<string?> LockActiveAccountRoleAsync(
        MySqlConnection conn, MySqlTransaction tx, Guid account, CancellationToken token)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@a AND enabled=1 FOR UPDATE";
        command.Parameters.AddWithValue("@a", account.ToString("D"));
        return await command.ExecuteScalarAsync(token) as string;
    }

    internal static async Task<bool> AuthorizeAdminAsync(
        MySqlConnection conn, MySqlTransaction tx, Guid account, Guid session, CancellationToken token)
    {
        // Website and account stores lock the account before the session.
        return await LockActiveAccountRoleAsync(conn, tx, account, token) == "Admin" &&
            await AuthorizeSessionAsync(conn, tx, account, session, token);
    }

    private static async Task<bool> AuthorizeTenantAsync(
        MySqlConnection conn, MySqlTransaction tx, Guid account, Guid session, string tenant, CancellationToken token)
    {
        var role = await LockActiveAccountRoleAsync(conn, tx, account, token);
        if (role is not ("Admin" or "Reseller" or "Customer") ||
            !await AuthorizeSessionAsync(conn, tx, account, session, token)) return false;
        if (role == "Admin") return true;

        await using var membership = conn.CreateCommand();
        membership.Transaction = tx;
        membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@a AND tenant_id=@tenant FOR UPDATE";
        membership.Parameters.AddWithValue("@a", account.ToString("D"));
        membership.Parameters.AddWithValue("@tenant", tenant);
        return await membership.ExecuteScalarAsync(token) is not null;
    }

    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,Guid actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor.ToString("D"));a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static bool ValidId(string? value)=>value is {Length:>0 and <=128}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidOptionalId(string? value,int max)=>value is null||value.Length==0||(value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'));
}

public sealed record ServicePlanLimits(
    int MaxWebsites,int MaxDomainsPerSite,int MaxDatabasesPerSite,int MaxBackupSetsPerSite,int MaxScheduledTasksPerSite,int MaxTransferAccountsPerSite,
    int DiskQuotaMb,int BandwidthQuotaMbMonth,int DatabaseQuotaMb,int BackupRetentionDays,int CpuLimitPercent,int PrivateMemoryMb,
    bool AllowPhp,bool AllowAspnet,bool AllowSsl);
