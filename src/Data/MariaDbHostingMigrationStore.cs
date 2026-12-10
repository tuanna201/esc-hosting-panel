using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record HostingMigrationSummary(
    Guid MigrationId,Guid SourceSiteId,Guid SourceBackupId,Guid TargetSubscriptionId,string TargetServerId,
    string TargetSiteName,string TargetHostname,int TargetPort,Guid? TargetSiteId,string State,string? ErrorCode,
    DateTime CreatedUtc,DateTime UpdatedUtc,DateTime? CompletedUtc);

public sealed record HostingMigrationPrepared(Guid MigrationId,string TargetTenantId);

public sealed partial class MariaDbHostingMigrationStore(string connectionString)
{
    public async Task<(AccountStateResult Result,HostingMigrationPrepared? Prepared)> PrepareAsync(
        Guid accountId,Guid sessionId,string sourceTenantId,Guid sourceSiteId,Guid sourceBackupId,Guid targetSubscriptionId,
        string? targetServerId,string? targetSiteName,string? targetHostname,int targetPort,CancellationToken token=default)
    {
        if(!ValidId(sourceTenantId,128)||sourceSiteId==Guid.Empty||sourceBackupId==Guid.Empty||targetSubscriptionId==Guid.Empty||
           !ValidId(targetServerId,128)||string.IsNullOrWhiteSpace(targetSiteName)||SiteValidator.Validate(new SiteRequest(targetSiteName,targetHostname,targetPort)).Count!=0)
            throw new ArgumentException("Invalid hosting migration request.");

        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return(AccountStateResult.Forbidden,null);

        string sourceServer,storageProvider,targetTenant;
        await using(var source=conn.CreateCommand())
        {
            source.Transaction=tx;source.CommandText=@"SELECT w.server_id,b.storage_provider
FROM hosting_websites w JOIN hosting_backup_sets b ON b.site_id=w.site_id
WHERE w.site_id=@site AND w.tenant_id=@tenant AND b.backup_id=@backup AND b.state='ready'
AND b.retention_until_utc>UTC_TIMESTAMP(6) AND b.manifest_sha256 IS NOT NULL
FOR UPDATE";
            source.Parameters.AddWithValue("@site",sourceSiteId.ToString("D"));source.Parameters.AddWithValue("@tenant",sourceTenantId);source.Parameters.AddWithValue("@backup",sourceBackupId.ToString("D"));
            await using var r=await source.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return(AccountStateResult.NotFound,null);
            sourceServer=r.GetString(0);storageProvider=r.GetString(1);
        }
        await using(var bad=conn.CreateCommand()){bad.Transaction=tx;bad.CommandText="SELECT COUNT(*) FROM hosting_backup_items WHERE backup_id=@backup AND (state<>'succeeded' OR sha256 IS NULL OR storage_key IS NULL OR size_bytes IS NULL)";bad.Parameters.AddWithValue("@backup",sourceBackupId.ToString("D"));if(Convert.ToInt64(await bad.ExecuteScalarAsync(token))!=0)return(AccountStateResult.Conflict,null);}
        if(storageProvider=="local"&&!string.Equals(sourceServer,targetServerId,StringComparison.Ordinal))return(AccountStateResult.Conflict,null);

        await using(var target=conn.CreateCommand())
        {
            target.Transaction=tx;target.CommandText=@"SELECT s.tenant_id
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id AND p.enabled=1
JOIN tenant_servers ts ON ts.tenant_id=s.tenant_id AND ts.server_id=@server
JOIN hosting_servers hs ON hs.server_id=ts.server_id AND hs.platform='windows' AND hs.enabled=1
WHERE s.subscription_id=@subscription AND s.status='active' AND s.quota_state='normal'
AND s.starts_utc<=UTC_TIMESTAMP(6) AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6))
AND (s.server_id IS NULL OR s.server_id=@server)
FOR UPDATE";
            target.Parameters.AddWithValue("@subscription",targetSubscriptionId.ToString("D"));target.Parameters.AddWithValue("@server",targetServerId);
            targetTenant=await target.ExecuteScalarAsync(token) as string??"";
            if(targetTenant.Length==0)return(AccountStateResult.Conflict,null);
        }

        var migrationId=Guid.NewGuid();
        await using(var insert=conn.CreateCommand())
        {
            insert.Transaction=tx;insert.CommandText=@"INSERT INTO hosting_migrations
(migration_id,source_site_id,source_backup_id,target_subscription_id,target_server_id,target_site_name,target_hostname,target_port,requested_by,state,created_utc,updated_utc)
VALUES(@id,@sourceSite,@sourceBackup,@subscription,@server,@name,@host,@port,@actor,'prepared',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id",migrationId.ToString("D"));insert.Parameters.AddWithValue("@sourceSite",sourceSiteId.ToString("D"));insert.Parameters.AddWithValue("@sourceBackup",sourceBackupId.ToString("D"));
            insert.Parameters.AddWithValue("@subscription",targetSubscriptionId.ToString("D"));insert.Parameters.AddWithValue("@server",targetServerId);insert.Parameters.AddWithValue("@name",targetSiteName.Trim());
            insert.Parameters.AddWithValue("@host",targetHostname!.ToLowerInvariant());insert.Parameters.AddWithValue("@port",targetPort);insert.Parameters.AddWithValue("@actor",accountId.ToString("D"));
            await insert.ExecuteNonQueryAsync(token);
        }

        await using(var db=conn.CreateCommand())
        {
            db.Transaction=tx;db.CommandText=@"SELECT DISTINCT i.database_id,i.engine,d.quota_mb
FROM hosting_backup_items i JOIN website_databases d ON d.database_id=i.database_id
WHERE i.backup_id=@backup AND i.item_kind='database' AND i.state='succeeded'
ORDER BY i.database_id";db.Parameters.AddWithValue("@backup",sourceBackupId.ToString("D"));
            var maps=new List<(Guid Db,string Engine,int Quota)>();await using(var r=await db.ExecuteReaderAsync(token))while(await r.ReadAsync(token))maps.Add((Guid.Parse(r.GetString(0)),r.GetString(1),checked((int)r.GetUInt32(2))));
            foreach(var map in maps)
            {
                await using var m=conn.CreateCommand();m.Transaction=tx;m.CommandText="INSERT INTO hosting_migration_databases(migration_id,source_database_id,engine,quota_mb) VALUES(@migration,@db,@engine,@quota)";
                m.Parameters.AddWithValue("@migration",migrationId.ToString("D"));m.Parameters.AddWithValue("@db",map.Db.ToString("D"));m.Parameters.AddWithValue("@engine",map.Engine);m.Parameters.AddWithValue("@quota",map.Quota);await m.ExecuteNonQueryAsync(token);
            }
        }
        await AuditAsync(conn,tx,accountId.ToString("D"),"hosting.migration.prepare",migrationId.ToString("D"),migrationId,token);
        await tx.CommitAsync(token);return(AccountStateResult.Success,new(migrationId,targetTenant));
    }

    public async Task<AccountStateResult> AttachTargetAsync(Guid accountId,Guid sessionId,Guid migrationId,Guid targetSiteId,CancellationToken token=default)
    {
        if(migrationId==Guid.Empty||targetSiteId==Guid.Empty)throw new ArgumentException("Invalid migration target.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"UPDATE hosting_migrations m
JOIN hosting_websites w ON w.site_id=@site AND w.subscription_id=m.target_subscription_id AND w.server_id=m.target_server_id
SET m.target_site_id=@site,m.state='provisioning',m.updated_utc=UTC_TIMESTAMP(6)
WHERE m.migration_id=@migration AND m.state='prepared' AND m.target_site_id IS NULL";
        cmd.Parameters.AddWithValue("@site",targetSiteId.ToString("D"));cmd.Parameters.AddWithValue("@migration",migrationId.ToString("D"));
        if(await cmd.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.Conflict;
        await AuditAsync(conn,tx,accountId.ToString("D"),"hosting.migration.provisioning",migrationId.ToString("D"),migrationId,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> MarkPreparationFailedAsync(Guid accountId,Guid sessionId,Guid migrationId,string error,CancellationToken token=default)
    {
        if(migrationId==Guid.Empty||!ValidError(error))throw new ArgumentException("Invalid migration failure.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE hosting_migrations SET state='needsAttention',error_code=@error,updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id AND state='prepared'";
        cmd.Parameters.AddWithValue("@error",error);cmd.Parameters.AddWithValue("@id",migrationId.ToString("D"));await cmd.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<HostingMigrationSummary>?> ListAsync(Guid accountId,Guid sessionId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT migration_id,source_site_id,source_backup_id,target_subscription_id,target_server_id,target_site_name,target_hostname,target_port,target_site_id,state,error_code,created_utc,updated_utc,completed_utc
FROM hosting_migrations ORDER BY created_utc DESC LIMIT 200";
        var list=new List<HostingMigrationSummary>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))list.Add(new(Guid.Parse(r.GetString(0)),Guid.Parse(r.GetString(1)),Guid.Parse(r.GetString(2)),Guid.Parse(r.GetString(3)),r.GetString(4),r.GetString(5),r.GetString(6),r.GetInt32(7),r.IsDBNull(8)?null:Guid.Parse(r.GetString(8)),r.GetString(9),r.IsDBNull(10)?null:r.GetString(10),DateTime.SpecifyKind(r.GetDateTime(11),DateTimeKind.Utc),DateTime.SpecifyKind(r.GetDateTime(12),DateTimeKind.Utc),r.IsDBNull(13)?null:DateTime.SpecifyKind(r.GetDateTime(13),DateTimeKind.Utc)));
        await r.DisposeAsync();await tx.CommitAsync(token);return list;
    }

    public async Task<int> AdvancePendingAsync(CancellationToken token=default)
    {
        var advanced=0;
        for(var iteration=0;iteration<20;iteration++)
        {
            await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
            Guid migrationId,requestedBy;string state,targetServer;Guid? targetSite;
            await using(var select=conn.CreateCommand())
            {
                select.Transaction=tx;select.CommandText=@"SELECT migration_id,state,target_site_id,target_server_id,requested_by
FROM hosting_migrations WHERE state IN('provisioning','databases','restoring','rollingBack')
ORDER BY updated_utc,migration_id LIMIT 1 FOR UPDATE SKIP LOCKED";
                await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.RollbackAsync(token);break;}
                migrationId=Guid.Parse(r.GetString(0));state=r.GetString(1);targetSite=r.IsDBNull(2)?null:Guid.Parse(r.GetString(2));targetServer=r.GetString(3);requestedBy=Guid.Parse(r.GetString(4));
            }
            var changed=false;
            if(state=="provisioning")changed=await AdvanceProvisioningAsync(conn,tx,migrationId,requestedBy,targetSite,targetServer,token);
            else if(state=="databases")changed=await AdvanceDatabasesAsync(conn,tx,migrationId,requestedBy,targetSite,targetServer,token);
            else if(state=="rollingBack")changed=await AdvanceRollbackAsync(conn,tx,migrationId,requestedBy,token);
            else changed=await AdvanceRestoreAsync(conn,tx,migrationId,requestedBy,token);
            if(changed)advanced++;
            else
            {
                await using var touch=conn.CreateCommand();touch.Transaction=tx;
                touch.CommandText="UPDATE hosting_migrations SET updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id";
                touch.Parameters.AddWithValue("@id",migrationId.ToString("D"));
                await touch.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
        }
        return advanced;
    }

    private static async Task<bool> AdvanceProvisioningAsync(MySqlConnection conn,MySqlTransaction tx,Guid migrationId,Guid actor,Guid? siteId,string targetServer,CancellationToken token)
    {
        if(siteId is null)return await FailAsync(conn,tx,migrationId,"target-site-missing",token);
        string jobState;
        await using(var job=conn.CreateCommand()){job.Transaction=tx;job.CommandText="SELECT j.state FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id WHERE w.site_id=@site FOR UPDATE";job.Parameters.AddWithValue("@site",siteId.Value.ToString("D"));jobState=await job.ExecuteScalarAsync(token) as string??"missing";}
        if(jobState is "queued" or "leased")return false;
        if(jobState!="succeeded")return await FailAsync(conn,tx,migrationId,"target-provisioning-failed",token);

        int maxDb=0,dbQuota=0;
        var quotaAvailable=false;
        await using(var quota=conn.CreateCommand())
        {
            quota.Transaction=tx;quota.CommandText=@"SELECT p.max_databases_per_site,p.database_quota_mb
FROM hosting_migrations m JOIN hosting_subscriptions s ON s.subscription_id=m.target_subscription_id JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE m.migration_id=@id AND s.status='active' AND s.quota_state='normal' FOR UPDATE";quota.Parameters.AddWithValue("@id",migrationId.ToString("D"));
            await using var r=await quota.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token)){maxDb=r.GetUInt16(0);dbQuota=checked((int)r.GetUInt32(1));quotaAvailable=true;}
        }
        if(!quotaAvailable)return await FailAsync(conn,tx,migrationId,"target-subscription-unavailable",token);

        var maps=new List<(Guid Source,string Engine,int Quota,string DatabaseName,string LoginName,string SourceServer)>();
        await using(var map=conn.CreateCommand()){map.Transaction=tx;map.CommandText=@"SELECT m.source_database_id,m.engine,m.quota_mb,d.database_name,d.login_name,d.server_id
FROM hosting_migration_databases m JOIN website_databases d ON d.database_id=m.source_database_id
WHERE m.migration_id=@id ORDER BY m.source_database_id FOR UPDATE";map.Parameters.AddWithValue("@id",migrationId.ToString("D"));await using var r=await map.ExecuteReaderAsync(token);while(await r.ReadAsync(token))maps.Add((Guid.Parse(r.GetString(0)),r.GetString(1),checked((int)r.GetUInt32(2)),r.GetString(3),r.GetString(4),r.GetString(5)));}
        if(maps.Count>maxDb||maps.Any(x=>x.Quota>dbQuota))return await FailAsync(conn,tx,migrationId,"target-database-quota",token);
        foreach(var map in maps)
        {
            await using(var cap=conn.CreateCommand()){cap.Transaction=tx;cap.CommandText="SELECT server_id FROM server_database_catalog WHERE server_id=@server AND engine=@engine AND enabled=1 FOR UPDATE";cap.Parameters.AddWithValue("@server",targetServer);cap.Parameters.AddWithValue("@engine",map.Engine);if(await cap.ExecuteScalarAsync(token) is null)return await FailAsync(conn,tx,migrationId,"target-database-engine",token);}
            var targetDb=Guid.NewGuid();var operation=Guid.NewGuid();var suffix=targetDb.ToString("N");
            var preserveNames=!string.Equals(map.SourceServer,targetServer,StringComparison.Ordinal);
            await using(var db=conn.CreateCommand()){db.Transaction=tx;db.CommandText=@"INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc)
VALUES(@id,@site,@server,@engine,@name,@login,@quota,'queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";db.Parameters.AddWithValue("@id",targetDb.ToString("D"));db.Parameters.AddWithValue("@site",siteId.Value.ToString("D"));db.Parameters.AddWithValue("@server",targetServer);db.Parameters.AddWithValue("@engine",map.Engine);db.Parameters.AddWithValue("@name",preserveNames?map.DatabaseName:"escd_"+suffix);db.Parameters.AddWithValue("@login",preserveNames?map.LoginName:"escu_"+suffix);db.Parameters.AddWithValue("@quota",map.Quota);try{await db.ExecuteNonQueryAsync(token);}catch(MySqlException ex)when(ex.Number==1062){return await FailAsync(conn,tx,migrationId,"target-database-name-conflict",token);}}
            await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO database_operations(operation_id,database_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@db,@actor,'create','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",operation.ToString("D"));op.Parameters.AddWithValue("@db",targetDb.ToString("D"));op.Parameters.AddWithValue("@actor",actor.ToString("D"));await op.ExecuteNonQueryAsync(token);}
            await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE hosting_migration_databases SET target_database_id=@target,target_operation_id=@op WHERE migration_id=@migration AND source_database_id=@source";update.Parameters.AddWithValue("@target",targetDb.ToString("D"));update.Parameters.AddWithValue("@op",operation.ToString("D"));update.Parameters.AddWithValue("@migration",migrationId.ToString("D"));update.Parameters.AddWithValue("@source",map.Source.ToString("D"));await update.ExecuteNonQueryAsync(token);}
        }
        if(maps.Count==0)return await QueueRestoreAsync(conn,tx,migrationId,actor,siteId.Value,token);
        await SetStateAsync(conn,tx,migrationId,"databases",null,token);return true;
    }

    private static async Task<bool> AdvanceDatabasesAsync(MySqlConnection conn,MySqlTransaction tx,Guid migrationId,Guid actor,Guid? siteId,string targetServer,CancellationToken token)
    {
        if(siteId is null)return await FailAsync(conn,tx,migrationId,"target-site-missing",token);
        var states=new List<string>();
        await using(var cmd=conn.CreateCommand()){cmd.Transaction=tx;cmd.CommandText=@"SELECT d.state FROM hosting_migration_databases m JOIN website_databases d ON d.database_id=m.target_database_id
WHERE m.migration_id=@id ORDER BY d.database_id FOR UPDATE";cmd.Parameters.AddWithValue("@id",migrationId.ToString("D"));await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))states.Add(r.GetString(0));}
        if(states.Any(x=>x=="needsAttention"))return await FailAsync(conn,tx,migrationId,"target-database-failed",token);
        if(states.Any(x=>x!="ready"))return false;
        await using(var secret=conn.CreateCommand())
        {
            secret.Transaction=tx;secret.CommandText=@"UPDATE database_one_time_secrets s
JOIN hosting_migration_databases m ON m.target_database_id=s.database_id
SET s.expires_utc=GREATEST(s.expires_utc,DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 24 HOUR))
WHERE m.migration_id=@migration AND s.consumed_utc IS NULL";
            secret.Parameters.AddWithValue("@migration",migrationId.ToString("D"));await secret.ExecuteNonQueryAsync(token);
        }
        return await QueueRestoreAsync(conn,tx,migrationId,actor,siteId.Value,token);
    }

    private static async Task<bool> QueueRestoreAsync(MySqlConnection conn,MySqlTransaction tx,Guid migrationId,Guid actor,Guid targetSiteId,CancellationToken token)
    {
        Guid sourceBackup=Guid.Empty;DateTime retention;string provider,prefix;string? endpoint,region,bucket;ulong total;string manifest;
        var sourceAvailable=false;
        await using(var src=conn.CreateCommand())
        {
            src.Transaction=tx;src.CommandText=@"SELECT b.backup_id,b.retention_until_utc,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix,b.total_size_bytes,b.manifest_sha256
FROM hosting_migrations m JOIN hosting_backup_sets b ON b.backup_id=m.source_backup_id
WHERE m.migration_id=@id AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6) FOR UPDATE";src.Parameters.AddWithValue("@id",migrationId.ToString("D"));
            await using var r=await src.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                sourceBackup=Guid.Parse(r.GetString(0));retention=DateTime.SpecifyKind(r.GetDateTime(1),DateTimeKind.Utc);provider=r.GetString(2);endpoint=r.IsDBNull(3)?null:r.GetString(3);region=r.IsDBNull(4)?null:r.GetString(4);bucket=r.IsDBNull(5)?null:r.GetString(5);prefix=r.GetString(6);total=r.GetUInt64(7);manifest=r.GetString(8);sourceAvailable=true;
            }
        }
        if(!sourceAvailable)return await FailAsync(conn,tx,migrationId,"source-backup-unavailable",token);
        var clone=Guid.NewGuid();var restore=Guid.NewGuid();
        await using(var set=conn.CreateCommand()){set.Transaction=tx;set.CommandText=@"INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,storage_provider,storage_endpoint,storage_region,storage_bucket,storage_prefix,state,created_utc,completed_utc,retention_until_utc,total_size_bytes,manifest_sha256,artifact_site_id,artifact_backup_id)
SELECT @clone,@site,@actor,scope_kind,storage_provider,storage_endpoint,storage_region,storage_bucket,storage_prefix,'ready',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),retention_until_utc,total_size_bytes,manifest_sha256,COALESCE(artifact_site_id,site_id),COALESCE(artifact_backup_id,backup_id)
FROM hosting_backup_sets WHERE backup_id=@source";set.Parameters.AddWithValue("@clone",clone.ToString("D"));set.Parameters.AddWithValue("@site",targetSiteId.ToString("D"));set.Parameters.AddWithValue("@actor",actor.ToString("D"));set.Parameters.AddWithValue("@source",sourceBackup.ToString("D"));await set.ExecuteNonQueryAsync(token);}

        var items=new List<(Guid SourceItem,string Kind,Guid? SourceDb,string? Engine,ulong Size,string Sha,string Storage)>();
        await using(var item=conn.CreateCommand()){item.Transaction=tx;item.CommandText="SELECT item_id,item_kind,database_id,engine,size_bytes,sha256,storage_key FROM hosting_backup_items WHERE backup_id=@backup AND state='succeeded' ORDER BY item_kind,item_id";item.Parameters.AddWithValue("@backup",sourceBackup.ToString("D"));await using var r=await item.ExecuteReaderAsync(token);while(await r.ReadAsync(token))items.Add((Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:Guid.Parse(r.GetString(2)),r.IsDBNull(3)?null:r.GetString(3),r.GetUInt64(4),r.GetString(5),r.GetString(6)));}
        foreach(var item in items)
        {
            Guid? targetDb=null;
            if(item.Kind=="database")
            {
                if(item.SourceDb is null)return await FailAsync(conn,tx,migrationId,"source-database-map-missing",token);
                await using var map=conn.CreateCommand();map.Transaction=tx;map.CommandText="SELECT target_database_id FROM hosting_migration_databases WHERE migration_id=@migration AND source_database_id=@source";map.Parameters.AddWithValue("@migration",migrationId.ToString("D"));map.Parameters.AddWithValue("@source",item.SourceDb.Value.ToString("D"));var value=await map.ExecuteScalarAsync(token) as string;if(value is null)return await FailAsync(conn,tx,migrationId,"target-database-map-missing",token);targetDb=Guid.Parse(value);
            }
            await using var copy=conn.CreateCommand();copy.Transaction=tx;copy.CommandText=@"INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,database_id,engine,state,size_bytes,sha256,storage_key,error_code)
VALUES(@item,@backup,@kind,@db,@engine,'succeeded',@size,@sha,@storage,NULL)";
            copy.Parameters.AddWithValue("@item",Guid.NewGuid().ToString("D"));copy.Parameters.AddWithValue("@backup",clone.ToString("D"));copy.Parameters.AddWithValue("@kind",item.Kind);copy.Parameters.AddWithValue("@db",(object?)targetDb?.ToString("D")??DBNull.Value);copy.Parameters.AddWithValue("@engine",(object?)item.Engine??DBNull.Value);copy.Parameters.AddWithValue("@size",item.Size);copy.Parameters.AddWithValue("@sha",item.Sha);copy.Parameters.AddWithValue("@storage",item.Storage);await copy.ExecuteNonQueryAsync(token);
        }
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@backup,@site,@actor,'restore','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",restore.ToString("D"));op.Parameters.AddWithValue("@backup",clone.ToString("D"));op.Parameters.AddWithValue("@site",targetSiteId.ToString("D"));op.Parameters.AddWithValue("@actor",actor.ToString("D"));await op.ExecuteNonQueryAsync(token);}
        await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE hosting_migrations SET restore_backup_id=@backup,restore_operation_id=@op,state='restoring',error_code=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id";update.Parameters.AddWithValue("@backup",clone.ToString("D"));update.Parameters.AddWithValue("@op",restore.ToString("D"));update.Parameters.AddWithValue("@id",migrationId.ToString("D"));await update.ExecuteNonQueryAsync(token);}
        await AuditAsync(conn,tx,actor.ToString("D"),"hosting.migration.restore.queued",migrationId.ToString("D"),migrationId,token);return true;
    }

    private static async Task<bool> AdvanceRestoreAsync(MySqlConnection conn,MySqlTransaction tx,Guid migrationId,Guid actor,CancellationToken token)
    {
        string? state;
        await using(var cmd=conn.CreateCommand()){cmd.Transaction=tx;cmd.CommandText=@"SELECT o.state FROM hosting_migrations m JOIN hosting_backup_operations o ON o.operation_id=m.restore_operation_id
WHERE m.migration_id=@id AND o.operation_kind='restore' FOR UPDATE";cmd.Parameters.AddWithValue("@id",migrationId.ToString("D"));state=await cmd.ExecuteScalarAsync(token) as string;}
        if(state is null)return await FailAsync(conn,tx,migrationId,"restore-operation-missing",token);
        if(state is "queued" or "leased")return false;
        if(state!="succeeded")return await FailAsync(conn,tx,migrationId,"restore-failed",token);
        await using var done=conn.CreateCommand();done.Transaction=tx;done.CommandText="UPDATE hosting_migrations SET state='awaitingVerification',error_code=NULL,updated_utc=UTC_TIMESTAMP(6),completed_utc=NULL WHERE migration_id=@id";done.Parameters.AddWithValue("@id",migrationId.ToString("D"));await done.ExecuteNonQueryAsync(token);
        await AuditAsync(conn,tx,actor.ToString("D"),"hosting.migration.awaiting-verification",migrationId.ToString("D"),migrationId,token);return true;
    }

    private static async Task<bool> FailAsync(MySqlConnection conn,MySqlTransaction tx,Guid id,string error,CancellationToken token){await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE hosting_migrations SET state='needsAttention',error_code=@error,updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id";cmd.Parameters.AddWithValue("@error",error);cmd.Parameters.AddWithValue("@id",id.ToString("D"));await cmd.ExecuteNonQueryAsync(token);return true;}
    private static async Task SetStateAsync(MySqlConnection conn,MySqlTransaction tx,Guid id,string state,string? error,CancellationToken token){await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE hosting_migrations SET state=@state,error_code=@error,updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id";cmd.Parameters.AddWithValue("@state",state);cmd.Parameters.AddWithValue("@error",(object?)error??DBNull.Value);cmd.Parameters.AddWithValue("@id",id.ToString("D"));await cmd.ExecuteNonQueryAsync(token);}
    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,CancellationToken token){await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",account.ToString("D"));s.Parameters.AddWithValue("@s",session.ToString("D"));if(await s.ExecuteScalarAsync(token) is null)return false;await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE";a.Parameters.AddWithValue("@a",account.ToString("D"));return await a.ExecuteScalarAsync(token) is not null;}
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,string actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@actor",actor);a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static bool ValidId(string? value,int max)=>value is {Length:>0}&&value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidError(string? value)=>value is {Length:>0 and <=64}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
}
