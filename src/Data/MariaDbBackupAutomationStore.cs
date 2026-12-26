using System.Security.Cryptography;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record BackupStorageSettings(string ServerId,string Provider,string? Endpoint,string? Region,string? Bucket,string Prefix,bool Enabled,DateTime UpdatedUtc);
public sealed record BackupScheduleSummary(Guid SiteId,string Scope,string Cadence,int? DayOfWeek,string TimeUtc,int RetentionDays,bool Enabled,DateTime? NextRunUtc,DateTime? LastEnqueuedUtc,DateTime UpdatedUtc,bool Inherited=false,int? KeepCount=null);
public sealed record RetentionCleanupLease(Guid OperationId,Guid LeaseToken,Guid BackupId,Guid SiteId,string StorageProvider,string? StorageEndpoint,string? StorageRegion,string? StorageBucket,string StoragePrefix,DateTime ExpiresUtc);
public sealed record BackupExportSummary(Guid ExportId,string State,DateTime CreatedUtc,DateTime ExpiresUtc,ulong? SizeBytes,string? Sha256,string? ErrorCode);
public sealed record BackupExportItem(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,ulong SizeBytes,string Sha256,string StorageKey);
public sealed record BackupExportLease(Guid OperationId,Guid LeaseToken,Guid ExportId,Guid BackupId,Guid SiteId,string ManifestSha256,string StorageProvider,string? StorageEndpoint,string? StorageRegion,string? StorageBucket,string StoragePrefix,IReadOnlyList<BackupExportItem> Items,DateTime ExpiresUtc);

public sealed partial class MariaDbBackupAutomationStore(string connectionString)
{
    public async Task<BackupStorageSettings?> GetStorageAsync(Guid accountId,Guid sessionId,string serverId,CancellationToken token=default)
    {
        if(!ValidId(serverId))throw new ArgumentException("Invalid server.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT server_id,provider,endpoint_url,region_name,bucket_name,object_prefix,enabled,updated_utc FROM server_backup_storage WHERE server_id=@server";cmd.Parameters.AddWithValue("@server",serverId);
        await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.CommitAsync(token);return new(serverId,"local",null,null,null,"esc-hosting",true,DateTime.UtcNow);}
        var result=new BackupStorageSettings(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.GetString(5),r.GetBoolean(6),DateTime.SpecifyKind(r.GetDateTime(7),DateTimeKind.Utc));await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> SetStorageAsync(Guid accountId,Guid sessionId,string serverId,string? provider,string? endpoint,string? region,string? bucket,string? prefix,bool enabled,CancellationToken token=default)
    {
        if(!ValidId(serverId)||provider is not ("local" or "s3"))throw new ArgumentException("Invalid backup storage.");
        prefix=string.IsNullOrWhiteSpace(prefix)?"esc-hosting":prefix.Trim().Trim('/');
        if(!ValidPrefix(prefix))throw new ArgumentException("Invalid object prefix.");
        if(provider=="local"){endpoint=null;region=null;bucket=null;}
        else
        {
            if(string.IsNullOrWhiteSpace(bucket)||bucket.Length>128||!bucket.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))throw new ArgumentException("Invalid bucket.");
            endpoint=string.IsNullOrWhiteSpace(endpoint)?null:endpoint.Trim().TrimEnd('/');
            region=string.IsNullOrWhiteSpace(region)?null:region.Trim();
            if(endpoint is null&&string.IsNullOrWhiteSpace(region))throw new ArgumentException("S3 region required when endpoint is omitted.");
            if(endpoint is not null&&(!Uri.TryCreate(endpoint,UriKind.Absolute,out var uri)||(uri.Scheme!="https"&&!(uri.Scheme=="http"&&uri.IsLoopback))))throw new ArgumentException("S3 endpoint must be HTTPS or loopback HTTP.");
        }
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using(var server=conn.CreateCommand()){server.Transaction=tx;server.CommandText="SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";server.Parameters.AddWithValue("@server",serverId);if(await server.ExecuteScalarAsync(token) is null)return AccountStateResult.NotFound;}
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO server_backup_storage(server_id,provider,endpoint_url,region_name,bucket_name,object_prefix,enabled,updated_utc)
VALUES(@server,@provider,@endpoint,@region,@bucket,@prefix,@enabled,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE provider=VALUES(provider),endpoint_url=VALUES(endpoint_url),region_name=VALUES(region_name),bucket_name=VALUES(bucket_name),object_prefix=VALUES(object_prefix),enabled=VALUES(enabled),updated_utc=UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@server",serverId);cmd.Parameters.AddWithValue("@provider",provider);cmd.Parameters.AddWithValue("@endpoint",(object?)endpoint??DBNull.Value);cmd.Parameters.AddWithValue("@region",(object?)region??DBNull.Value);cmd.Parameters.AddWithValue("@bucket",(object?)bucket??DBNull.Value);cmd.Parameters.AddWithValue("@prefix",prefix);cmd.Parameters.AddWithValue("@enabled",enabled);await cmd.ExecuteNonQueryAsync(token);
        await AuditAsync(conn,tx,accountId,"backup.storage.update",serverId,Guid.NewGuid(),token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<BackupScheduleSummary?> GetScheduleAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT scope_kind,cadence_kind,day_of_week,time_utc,retention_days,enabled,next_run_utc,last_enqueued_utc,updated_utc,inherited,keep_count FROM website_backup_schedules WHERE site_id=@site";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.CommitAsync(token);return new(siteId,"full","daily",null,"02:00",7,false,null,null,DateTime.UtcNow);}
        var result=new BackupScheduleSummary(siteId,r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetByte(2),TimeOnly.FromTimeSpan(r.GetTimeSpan(3)).ToString("HH:mm"),r.GetUInt16(4),r.GetBoolean(5),r.IsDBNull(6)?null:DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc),r.IsDBNull(7)?null:DateTime.SpecifyKind(r.GetDateTime(7),DateTimeKind.Utc),DateTime.SpecifyKind(r.GetDateTime(8),DateTimeKind.Utc),r.GetBoolean(9),r.IsDBNull(10)?null:r.GetUInt16(10));await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> SetScheduleAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,string? scope,string? cadence,int? dayOfWeek,string? timeUtc,int retentionDays,bool enabled,CancellationToken token=default,int? keepCount=null)
    {
        if(keepCount is <1 or >60)throw new ArgumentException("Invalid backup schedule.");
        if(scope is not ("files" or "databases" or "full")||cadence is not ("daily" or "weekly")||retentionDays is <1 or >90||!TimeOnly.TryParseExact(timeUtc,"HH:mm",out var time))throw new ArgumentException("Invalid backup schedule.");
        if(cadence=="weekly"&&(dayOfWeek is <0 or >6))throw new ArgumentException("Weekly day required.");
        if(cadence=="daily")dayOfWeek=null;
        DateTime? next=enabled?NextRun(DateTime.UtcNow,cadence,dayOfWeek,time):null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return auth;
        var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenantId,siteId,token);
        if(quota is not null&&retentionDays>quota.BackupRetentionDays)return AccountStateResult.Conflict;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO website_backup_schedules(site_id,updated_by,scope_kind,cadence_kind,day_of_week,time_utc,retention_days,keep_count,enabled,next_run_utc,last_enqueued_utc,updated_utc)
VALUES(@site,@actor,@scope,@cadence,@day,@time,@retention,@keep,@enabled,@next,NULL,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE inherited=0,updated_by=VALUES(updated_by),scope_kind=VALUES(scope_kind),cadence_kind=VALUES(cadence_kind),day_of_week=VALUES(day_of_week),time_utc=VALUES(time_utc),retention_days=VALUES(retention_days),keep_count=VALUES(keep_count),enabled=VALUES(enabled),next_run_utc=VALUES(next_run_utc),updated_utc=UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));cmd.Parameters.AddWithValue("@actor",accountId.ToString("D"));cmd.Parameters.AddWithValue("@scope",scope);cmd.Parameters.AddWithValue("@cadence",cadence);cmd.Parameters.AddWithValue("@day",(object?)dayOfWeek??DBNull.Value);cmd.Parameters.AddWithValue("@time",time.ToTimeSpan());cmd.Parameters.AddWithValue("@retention",retentionDays);cmd.Parameters.AddWithValue("@keep",(object?)keepCount??DBNull.Value);cmd.Parameters.AddWithValue("@enabled",enabled);cmd.Parameters.AddWithValue("@next",(object?)next??DBNull.Value);await cmd.ExecuteNonQueryAsync(token);
        await AuditAsync(conn,tx,accountId,"backup.schedule.update",siteId.ToString("D"),Guid.NewGuid(),token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<int> EnqueueDueSchedulesAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return 0;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return 0;

        await MaterializeInheritedAsync(conn,tx,identity.ServerId,200,token);
        var due=new List<(Guid SiteId,Guid Actor,string Scope,string Cadence,int? Day,TimeOnly Time,int Retention,int? Keep)>();
        await using(var cmd=conn.CreateCommand()){cmd.Transaction=tx;cmd.CommandText=@"SELECT s.site_id,s.updated_by,s.scope_kind,s.cadence_kind,s.day_of_week,s.time_utc,s.retention_days,s.keep_count
FROM website_backup_schedules s
JOIN hosting_websites w ON w.site_id=s.site_id AND w.server_id=@server
WHERE s.enabled=1 AND s.next_run_utc IS NOT NULL AND s.next_run_utc<=UTC_TIMESTAMP(6)
ORDER BY s.next_run_utc,s.site_id LIMIT 10 FOR UPDATE SKIP LOCKED";cmd.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))due.Add((Guid.Parse(r.GetString(0)),Guid.Parse(r.GetString(1)),r.GetString(2),r.GetString(3),r.IsDBNull(4)?null:r.GetByte(4),TimeOnly.FromTimeSpan(r.GetTimeSpan(5)),r.GetUInt16(6),r.IsDBNull(7)?null:r.GetUInt16(7)));}

        var count=0;
        foreach(var schedule in due)
        {
            var retention=schedule.Retention;
            await using(var siteLock=conn.CreateCommand()){siteLock.Transaction=tx;siteLock.CommandText="SELECT tenant_id FROM hosting_websites WHERE site_id=@site AND server_id=@server FOR UPDATE";siteLock.Parameters.AddWithValue("@site",schedule.SiteId.ToString("D"));siteLock.Parameters.AddWithValue("@server",identity.ServerId);var tenant=await siteLock.ExecuteScalarAsync(token) as string;if(tenant is null)continue;
                var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenant,schedule.SiteId,token);
                if(quota is not null)retention=Math.Min(schedule.Retention,quota.BackupRetentionDays);
                if(quota is not null&&!await MariaDbHostingQuota.CanAddBackupAsync(conn,tx,schedule.SiteId,quota,retention,token)){await AdvanceScheduleAsync(conn,tx,schedule.SiteId,schedule.Cadence,schedule.Day,schedule.Time,false,token);continue;}}
            await using(var active=conn.CreateCommand()){active.Transaction=tx;active.CommandText="SELECT COUNT(*) FROM hosting_backup_operations WHERE site_id=@site AND operation_kind='create' AND state IN('queued','leased')";active.Parameters.AddWithValue("@site",schedule.SiteId.ToString("D"));if(Convert.ToInt64(await active.ExecuteScalarAsync(token))!=0){await AdvanceScheduleAsync(conn,tx,schedule.SiteId,schedule.Cadence,schedule.Day,schedule.Time,false,token);continue;}}
            var storage=await ReadStorageAsync(conn,tx,identity.ServerId,token);
            var backupId=Guid.NewGuid();var operationId=Guid.NewGuid();
            await using(var set=conn.CreateCommand()){set.Transaction=tx;set.CommandText=@"INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,origin,storage_provider,storage_endpoint,storage_region,storage_bucket,storage_prefix,state,created_utc,retention_until_utc)
VALUES(@backup,@site,@actor,@scope,'scheduled',@provider,@endpoint,@region,@bucket,@prefix,'queued',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @days DAY))";
                set.Parameters.AddWithValue("@backup",backupId.ToString("D"));set.Parameters.AddWithValue("@site",schedule.SiteId.ToString("D"));set.Parameters.AddWithValue("@actor",schedule.Actor.ToString("D"));set.Parameters.AddWithValue("@scope",schedule.Scope);set.Parameters.AddWithValue("@provider",storage.Provider);set.Parameters.AddWithValue("@endpoint",(object?)storage.Endpoint??DBNull.Value);set.Parameters.AddWithValue("@region",(object?)storage.Region??DBNull.Value);set.Parameters.AddWithValue("@bucket",(object?)storage.Bucket??DBNull.Value);set.Parameters.AddWithValue("@prefix",storage.Prefix);set.Parameters.AddWithValue("@days",retention);await set.ExecuteNonQueryAsync(token);}
            if(schedule.Scope is "files" or "full"){await using var item=conn.CreateCommand();item.Transaction=tx;item.CommandText="INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state) VALUES(@item,@backup,'files','queued')";item.Parameters.AddWithValue("@item",Guid.NewGuid().ToString("D"));item.Parameters.AddWithValue("@backup",backupId.ToString("D"));await item.ExecuteNonQueryAsync(token);}
            if(schedule.Scope is "databases" or "full")
            {
                var dbs=new List<(Guid Id,string Engine)>();await using(var db=conn.CreateCommand()){db.Transaction=tx;db.CommandText="SELECT database_id,engine FROM website_databases WHERE site_id=@site AND state='ready' ORDER BY database_id";db.Parameters.AddWithValue("@site",schedule.SiteId.ToString("D"));await using var r=await db.ExecuteReaderAsync(token);while(await r.ReadAsync(token))dbs.Add((Guid.Parse(r.GetString(0)),r.GetString(1)));}
                if(schedule.Scope=="databases"&&dbs.Count==0)
                {
                    await using var skip=conn.CreateCommand();skip.Transaction=tx;skip.CommandText="DELETE FROM hosting_backup_sets WHERE backup_id=@backup";skip.Parameters.AddWithValue("@backup",backupId.ToString("D"));await skip.ExecuteNonQueryAsync(token);
                    await AdvanceScheduleAsync(conn,tx,schedule.SiteId,schedule.Cadence,schedule.Day,schedule.Time,false,token);continue;
                }
                foreach(var db in dbs){await using var item=conn.CreateCommand();item.Transaction=tx;item.CommandText="INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,database_id,engine,state) VALUES(@item,@backup,'database',@db,@engine,'queued')";item.Parameters.AddWithValue("@item",Guid.NewGuid().ToString("D"));item.Parameters.AddWithValue("@backup",backupId.ToString("D"));item.Parameters.AddWithValue("@db",db.Id.ToString("D"));item.Parameters.AddWithValue("@engine",db.Engine);await item.ExecuteNonQueryAsync(token);}
            }
            await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@backup,@site,@actor,'create','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@backup",backupId.ToString("D"));op.Parameters.AddWithValue("@site",schedule.SiteId.ToString("D"));op.Parameters.AddWithValue("@actor",schedule.Actor.ToString("D"));await op.ExecuteNonQueryAsync(token);}
            if(schedule.Keep is int keep)await ExpireOldScheduledAsync(conn,tx,schedule.SiteId,keep,token);
            await AdvanceScheduleAsync(conn,tx,schedule.SiteId,schedule.Cadence,schedule.Day,schedule.Time,true,token);count++;
        }
        await tx.CommitAsync(token);return count;
    }

    public async Task<RetentionCleanupLease?> TryClaimRetentionCleanupAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        // Never automatically replay expired work; admin recovery quarantines it.

        Guid backupId,siteId;string provider,prefix;string? endpoint,region,bucket;
        await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText=@"SELECT b.backup_id,b.site_id,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix
FROM hosting_backup_sets b JOIN hosting_websites w ON w.site_id=b.site_id AND w.server_id=@server
WHERE b.state='ready' AND b.artifact_backup_id IS NULL AND b.retention_until_utc<=UTC_TIMESTAMP(6)
AND NOT EXISTS(SELECT 1 FROM hosting_migrations m WHERE m.source_backup_id=b.backup_id AND m.state NOT IN ('rolledBack','cancelled'))
AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o WHERE o.backup_id=b.backup_id AND o.state IN('queued','leased','needsAttention'))
ORDER BY b.retention_until_utc,b.backup_id LIMIT 1 FOR UPDATE SKIP LOCKED";select.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;backupId=Guid.Parse(r.GetString(0));siteId=Guid.Parse(r.GetString(1));provider=r.GetString(2);endpoint=r.IsDBNull(3)?null:r.GetString(3);region=r.IsDBNull(4)?null:r.GetString(4);bucket=r.IsDBNull(5)?null:r.GetString(5);prefix=r.GetString(6);}
        var operationId=Guid.NewGuid();var lease=Guid.NewGuid();
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) SELECT @op,@backup,@site,requested_by,'cleanup','leased',UTC_TIMESTAMP(6),@lease,DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 MINUTE) FROM hosting_backup_sets WHERE backup_id=@backup";op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@backup",backupId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));op.Parameters.AddWithValue("@lease",lease.ToString("D"));try{if(await op.ExecuteNonQueryAsync(token)!=1)return null;}catch(MySqlException ex) when(ex.Number==1062){return null;}}
        await using(var state=conn.CreateCommand()){state.Transaction=tx;state.CommandText="UPDATE hosting_backup_sets SET state='deleting' WHERE backup_id=@backup AND state='ready'";state.Parameters.AddWithValue("@backup",backupId.ToString("D"));if(await state.ExecuteNonQueryAsync(token)!=1)return null;}
        await tx.CommitAsync(token);return new(operationId,lease,backupId,siteId,provider,endpoint,region,bucket,prefix,DateTime.UtcNow.AddMinutes(30));
    }

    public async Task<bool> CompleteRetentionCleanupAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,bool success,string? errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty)return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText=@"UPDATE hosting_backup_operations o JOIN hosting_backup_sets b ON b.backup_id=o.backup_id JOIN hosting_websites w ON w.site_id=b.site_id
SET o.state=@opState,o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=UTC_TIMESTAMP(6),o.error_code=@error,b.state=@backupState
WHERE o.operation_id=@op AND o.operation_kind='cleanup' AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        update.Parameters.AddWithValue("@opState",success?"succeeded":"needsAttention");update.Parameters.AddWithValue("@backupState",success?"deleted":"needsAttention");update.Parameters.AddWithValue("@error",(object?)errorCode??DBNull.Value);update.Parameters.AddWithValue("@op",operationId.ToString("D"));update.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));update.Parameters.AddWithValue("@server",identity.ServerId);if(await update.ExecuteNonQueryAsync(token)!=1)return false;await tx.CommitAsync(token);return true;
    }

    public async Task<(AccountStateResult Result,Guid ExportId,Guid OperationId)> RequestExportAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return(auth,Guid.Empty,Guid.Empty);
        await using(var backup=conn.CreateCommand()){backup.Transaction=tx;backup.CommandText="SELECT backup_id FROM hosting_backup_sets WHERE backup_id=@backup AND site_id=@site AND artifact_backup_id IS NULL AND state='ready' AND retention_until_utc>UTC_TIMESTAMP(6) FOR UPDATE";backup.Parameters.AddWithValue("@backup",backupId.ToString("D"));backup.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await backup.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,Guid.Empty,Guid.Empty);}
        var exportId=Guid.NewGuid();var operationId=Guid.NewGuid();
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@backup,@site,@actor,'export','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@backup",backupId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));op.Parameters.AddWithValue("@actor",accountId.ToString("D"));try{await op.ExecuteNonQueryAsync(token);}catch(MySqlException ex) when(ex.Number==1062){return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);}}
        await using(var ex=conn.CreateCommand()){ex.Transaction=tx;ex.CommandText="INSERT INTO hosting_backup_exports(export_id,backup_id,site_id,operation_id,requested_by,state,created_utc,expires_utc) VALUES(@export,@backup,@site,@op,@actor,'queued',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR))";ex.Parameters.AddWithValue("@export",exportId.ToString("D"));ex.Parameters.AddWithValue("@backup",backupId.ToString("D"));ex.Parameters.AddWithValue("@site",siteId.ToString("D"));ex.Parameters.AddWithValue("@op",operationId.ToString("D"));ex.Parameters.AddWithValue("@actor",accountId.ToString("D"));await ex.ExecuteNonQueryAsync(token);}
        await AuditAsync(conn,tx,accountId,"backup.export.requested",backupId.ToString("D"),operationId,token);await tx.CommitAsync(token);return(AccountStateResult.Success,exportId,operationId);
    }

    public async Task<IReadOnlyList<BackupExportSummary>?> ListExportsAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT export_id,state,created_utc,expires_utc,size_bytes,sha256,error_code FROM hosting_backup_exports WHERE backup_id=@backup AND site_id=@site ORDER BY created_utc DESC LIMIT 10";cmd.Parameters.AddWithValue("@backup",backupId.ToString("D"));cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));var result=new List<BackupExportSummary>();await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),DateTime.SpecifyKind(r.GetDateTime(2),DateTimeKind.Utc),DateTime.SpecifyKind(r.GetDateTime(3),DateTimeKind.Utc),r.IsDBNull(4)?null:r.GetUInt64(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6)));await tx.CommitAsync(token);return result;
    }

    public async Task<BackupExportLease?> TryClaimExportAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        // Never automatically replay expired work; admin recovery quarantines it.

        Guid operationId,exportId,backupId,siteId;string manifest,provider,prefix;string? endpoint,region,bucket;
        await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText=@"SELECT o.operation_id,e.export_id,b.backup_id,b.site_id,b.manifest_sha256,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix
FROM hosting_backup_operations o JOIN hosting_backup_exports e ON e.operation_id=o.operation_id AND e.state='queued'
JOIN hosting_backup_sets b ON b.backup_id=e.backup_id AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6)
JOIN hosting_websites w ON w.site_id=b.site_id AND w.server_id=@server
WHERE o.operation_kind='export' AND o.state='queued' ORDER BY o.created_utc LIMIT 1 FOR UPDATE SKIP LOCKED";select.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;operationId=Guid.Parse(r.GetString(0));exportId=Guid.Parse(r.GetString(1));backupId=Guid.Parse(r.GetString(2));siteId=Guid.Parse(r.GetString(3));manifest=r.GetString(4);provider=r.GetString(5);endpoint=r.IsDBNull(6)?null:r.GetString(6);region=r.IsDBNull(7)?null:r.GetString(7);bucket=r.IsDBNull(8)?null:r.GetString(8);prefix=r.GetString(9);}
        var items=new List<BackupExportItem>();await using(var item=conn.CreateCommand()){item.Transaction=tx;item.CommandText="SELECT item_id,item_kind,database_id,engine,size_bytes,sha256,storage_key FROM hosting_backup_items WHERE backup_id=@backup AND state='succeeded' ORDER BY item_kind,item_id";item.Parameters.AddWithValue("@backup",backupId.ToString("D"));await using var r=await item.ExecuteReaderAsync(token);while(await r.ReadAsync(token))items.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:Guid.Parse(r.GetString(2)),r.IsDBNull(3)?null:r.GetString(3),r.GetUInt64(4),r.GetString(5),r.GetString(6)));}
        if(items.Count==0)return null;var lease=Guid.NewGuid();
        await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE hosting_backup_operations o JOIN hosting_backup_exports e ON e.operation_id=o.operation_id SET o.state='leased',o.lease_token=@lease,o.lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 60 MINUTE),e.state='building' WHERE o.operation_id=@op AND o.state='queued' AND e.state='queued'";update.Parameters.AddWithValue("@lease",lease.ToString("D"));update.Parameters.AddWithValue("@op",operationId.ToString("D"));if(await update.ExecuteNonQueryAsync(token)!=1)return null;}
        await tx.CommitAsync(token);return new(operationId,lease,exportId,backupId,siteId,manifest,provider,endpoint,region,bucket,prefix,items,DateTime.UtcNow.AddMinutes(60));
    }

    public async Task<bool> ValidateExportUploadAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,Guid exportId,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT e.export_id FROM hosting_backup_exports e JOIN hosting_backup_operations o ON o.operation_id=e.operation_id JOIN hosting_websites w ON w.site_id=e.site_id
WHERE e.export_id=@export AND e.state='building' AND o.operation_id=@op AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server FOR UPDATE";
        cmd.Parameters.AddWithValue("@export",exportId.ToString("D"));cmd.Parameters.AddWithValue("@op",operationId.ToString("D"));cmd.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));cmd.Parameters.AddWithValue("@server",identity.ServerId);var ok=await cmd.ExecuteScalarAsync(token) is not null;await tx.CommitAsync(token);return ok;
    }

    public async Task<bool> FailExportAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,Guid exportId,string errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty||exportId==Guid.Empty||string.IsNullOrWhiteSpace(errorCode)||errorCode.Length>64)return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"UPDATE hosting_backup_exports e JOIN hosting_backup_operations o ON o.operation_id=e.operation_id JOIN hosting_websites w ON w.site_id=e.site_id
SET e.state='needsAttention',e.error_code=@error,o.state='needsAttention',o.error_code=@error,o.lease_token=NULL,o.lease_until_utc=NULL
WHERE e.export_id=@export AND o.operation_id=@op AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        cmd.Parameters.AddWithValue("@error",errorCode);cmd.Parameters.AddWithValue("@export",exportId.ToString("D"));cmd.Parameters.AddWithValue("@op",operationId.ToString("D"));cmd.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));cmd.Parameters.AddWithValue("@server",identity.ServerId);if(await cmd.ExecuteNonQueryAsync(token)!=1)return false;await tx.CommitAsync(token);return true;
    }

    public async Task<bool> CompleteExportUploadAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,Guid exportId,ulong size,string sha256,CancellationToken token=default)
    {
        if(!ValidSha(sha256)||size==0)return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"UPDATE hosting_backup_exports e JOIN hosting_backup_operations o ON o.operation_id=e.operation_id JOIN hosting_websites w ON w.site_id=e.site_id
SET e.state='ready',e.size_bytes=@size,e.sha256=@sha,o.state='succeeded',o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=UTC_TIMESTAMP(6)
WHERE e.export_id=@export AND o.operation_id=@op AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        cmd.Parameters.AddWithValue("@size",size);cmd.Parameters.AddWithValue("@sha",sha256);cmd.Parameters.AddWithValue("@export",exportId.ToString("D"));cmd.Parameters.AddWithValue("@op",operationId.ToString("D"));cmd.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));cmd.Parameters.AddWithValue("@server",identity.ServerId);if(await cmd.ExecuteNonQueryAsync(token)!=1)return false;await tx.CommitAsync(token);return true;
    }

    public async Task<(AccountStateResult Result,string? Ticket)> IssueExportDownloadTicketAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,Guid exportId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return(auth,null);
        await using(var verify=conn.CreateCommand()){verify.Transaction=tx;verify.CommandText="SELECT export_id FROM hosting_backup_exports WHERE export_id=@export AND backup_id=@backup AND site_id=@site AND state='ready' AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";verify.Parameters.AddWithValue("@export",exportId.ToString("D"));verify.Parameters.AddWithValue("@backup",backupId.ToString("D"));verify.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await verify.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,null);}
        var raw=RandomNumberGenerator.GetBytes(32);var hash=SHA256.HashData(raw);
        try
        {
            var ticket=Convert.ToBase64String(raw).TrimEnd('=').Replace('+','-').Replace('/','_');
            await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE hosting_backup_exports SET download_token_hash=@hash,download_token_expires_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE) WHERE export_id=@export";update.Parameters.AddWithValue("@hash",hash);update.Parameters.AddWithValue("@export",exportId.ToString("D"));await update.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);return(AccountStateResult.Success,ticket);
        }
        finally{CryptographicOperations.ZeroMemory(raw);CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<(AccountStateResult Result,string? Sha256,ulong? Size)> ConsumeExportDownloadTicketAsync(Guid siteId,Guid backupId,Guid exportId,string? ticket,CancellationToken token=default)
    {
        if(siteId==Guid.Empty||backupId==Guid.Empty||exportId==Guid.Empty||string.IsNullOrWhiteSpace(ticket))return(AccountStateResult.Forbidden,null,null);
        byte[] raw;
        try{raw=DecodeBase64Url(ticket);}
        catch(FormatException){return(AccountStateResult.Forbidden,null,null);}
        if(raw.Length!=32){CryptographicOperations.ZeroMemory(raw);return(AccountStateResult.Forbidden,null,null);}
        var hash=SHA256.HashData(raw);CryptographicOperations.ZeroMemory(raw);
        try
        {
            await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
            string sha;ulong size;
            await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText=@"SELECT sha256,size_bytes FROM hosting_backup_exports
WHERE export_id=@export AND backup_id=@backup AND site_id=@site AND state='ready' AND expires_utc>UTC_TIMESTAMP(6)
AND download_token_hash=@hash AND download_token_expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";select.Parameters.AddWithValue("@export",exportId.ToString("D"));select.Parameters.AddWithValue("@backup",backupId.ToString("D"));select.Parameters.AddWithValue("@site",siteId.ToString("D"));select.Parameters.AddWithValue("@hash",hash);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return(AccountStateResult.NotFound,null,null);sha=r.GetString(0);size=r.GetUInt64(1);}
            await using(var consume=conn.CreateCommand()){consume.Transaction=tx;consume.CommandText="UPDATE hosting_backup_exports SET download_token_hash=NULL,download_token_expires_utc=NULL,last_download_utc=UTC_TIMESTAMP(6) WHERE export_id=@export AND download_token_hash=@hash";consume.Parameters.AddWithValue("@export",exportId.ToString("D"));consume.Parameters.AddWithValue("@hash",hash);if(await consume.ExecuteNonQueryAsync(token)!=1)return(AccountStateResult.Conflict,null,null);}
            await tx.CommitAsync(token);return(AccountStateResult.Success,sha,size);
        }
        finally{CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<(AccountStateResult Result,string? Sha256,ulong? Size)> AuthorizeExportDownloadAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,Guid exportId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth!=AccountStateResult.Success)return(auth,null,null);
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT sha256,size_bytes FROM hosting_backup_exports WHERE export_id=@export AND backup_id=@backup AND site_id=@site AND state='ready' AND expires_utc>UTC_TIMESTAMP(6)";cmd.Parameters.AddWithValue("@export",exportId.ToString("D"));cmd.Parameters.AddWithValue("@backup",backupId.ToString("D"));cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return(AccountStateResult.NotFound,null,null);var result=(AccountStateResult.Success,r.GetString(0),(ulong?)r.GetUInt64(1));await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<IReadOnlyList<Guid>> ListExpiredExportIdsAsync(int limit=100,CancellationToken token=default)
    {
        limit=Math.Clamp(limit,1,500);await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var cmd=conn.CreateCommand();cmd.CommandText="SELECT export_id FROM hosting_backup_exports WHERE expires_utc<=UTC_TIMESTAMP(6) AND state<>'expired' ORDER BY expires_utc LIMIT "+limit;var result=new List<Guid>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))result.Add(Guid.Parse(r.GetString(0)));return result;
    }

    public async Task MarkExportExpiredAsync(Guid exportId,CancellationToken token=default)
    {
        if(exportId==Guid.Empty)return;await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"UPDATE hosting_backup_exports e JOIN hosting_backup_operations o ON o.operation_id=e.operation_id
SET e.state='expired',e.download_token_hash=NULL,e.download_token_expires_utc=NULL,
 o.state=CASE WHEN o.state IN('queued','leased','needsAttention') THEN 'expired' ELSE o.state END,
 o.lease_token=NULL,o.lease_until_utc=NULL
WHERE e.export_id=@export AND e.expires_utc<=UTC_TIMESTAMP(6)";cmd.Parameters.AddWithValue("@export",exportId.ToString("D"));await cmd.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);
    }

    private static async Task AdvanceScheduleAsync(MySqlConnection conn, MySqlTransaction tx, Guid siteId,
        string cadence, int? day, TimeOnly time, bool enqueued, CancellationToken token)
    {
        var next = NextRun(DateTime.UtcNow.AddSeconds(1), cadence, day, time);
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_backup_schedules
SET last_enqueued_utc=IF(@enqueued,UTC_TIMESTAMP(6),last_enqueued_utc),next_run_utc=@next
WHERE site_id=@site";
        update.Parameters.AddWithValue("@enqueued", enqueued);
        update.Parameters.AddWithValue("@next", next);
        update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await update.ExecuteNonQueryAsync(token);
    }
    private static DateTime NextRun(DateTime nowUtc,string cadence,int? day,TimeOnly time)
    {
        nowUtc=DateTime.SpecifyKind(nowUtc,DateTimeKind.Utc);var candidate=nowUtc.Date+time.ToTimeSpan();
        if(cadence=="daily")return candidate>nowUtc?candidate:candidate.AddDays(1);
        var target=day??throw new ArgumentException("Weekly day required.");var delta=(target-(int)nowUtc.DayOfWeek+7)%7;candidate=nowUtc.Date.AddDays(delta)+time.ToTimeSpan();return candidate>nowUtc?candidate:candidate.AddDays(7);
    }

    private sealed record StorageSnapshot(string Provider,string? Endpoint,string? Region,string? Bucket,string Prefix);
    private static async Task<StorageSnapshot> ReadStorageAsync(MySqlConnection conn,MySqlTransaction tx,string serverId,CancellationToken token){await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT provider,endpoint_url,region_name,bucket_name,object_prefix FROM server_backup_storage WHERE server_id=@server AND enabled=1";cmd.Parameters.AddWithValue("@server",serverId);await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return new("local",null,null,null,"esc-hosting");return new(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4));}

    private static async Task<AccountStateResult> AuthorizeSiteAsync(MySqlConnection conn,MySqlTransaction tx,Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token)
    {
        if(!ValidId(tenantId)||siteId==Guid.Empty)return AccountStateResult.Forbidden;await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT role_name FROM panel_accounts WHERE account_id=@a AND enabled=1 FOR UPDATE";a.Parameters.AddWithValue("@a",accountId.ToString("D"));var role=await a.ExecuteScalarAsync(token) as string;if(role is not ("Admin" or "Reseller" or "Customer"))return AccountStateResult.Forbidden;
        await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",accountId.ToString("D"));s.Parameters.AddWithValue("@s",sessionId.ToString("D"));if(await s.ExecuteScalarAsync(token) is null)return AccountStateResult.Forbidden;
        if(role!="Admin"){await using var m=conn.CreateCommand();m.Transaction=tx;m.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@a AND tenant_id=@t FOR UPDATE";m.Parameters.AddWithValue("@a",accountId.ToString("D"));m.Parameters.AddWithValue("@t",tenantId);if(await m.ExecuteScalarAsync(token) is null)return AccountStateResult.Forbidden;}
        await using var site=conn.CreateCommand();site.Transaction=tx;site.CommandText="SELECT site_id FROM hosting_websites WHERE site_id=@site AND tenant_id=@tenant FOR UPDATE";site.Parameters.AddWithValue("@site",siteId.ToString("D"));site.Parameters.AddWithValue("@tenant",tenantId);return await site.ExecuteScalarAsync(token) is null?AccountStateResult.NotFound:AccountStateResult.Success;
    }
    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid accountId,Guid sessionId,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE";a.Parameters.AddWithValue("@a",accountId.ToString("D"));if(await a.ExecuteScalarAsync(token) is null)return false;await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",accountId.ToString("D"));s.Parameters.AddWithValue("@s",sessionId.ToString("D"));return await s.ExecuteScalarAsync(token) is not null;}
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,Guid actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor.ToString("D"));a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static byte[] DecodeBase64Url(string value){var normalized=value.Replace('-','+').Replace('_','/');normalized+=(normalized.Length%4) switch{2=>"==",3=>"=",0=>"",_=>throw new FormatException()};return Convert.FromBase64String(normalized);}
    private static bool ValidId(string? value)=>value is {Length:>0 and <=128}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidPrefix(string value)=>value is {Length:>=1 and <=128}&&!value.Contains("..",StringComparison.Ordinal)&&!value.Contains('\\')&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '/' or '-' or '_' or '.');
    private static bool ValidSha(string value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit)&&value==value.ToUpperInvariant();
}
