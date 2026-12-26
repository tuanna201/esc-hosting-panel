using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record BackupSummary(Guid BackupId,string Scope,string State,DateTime CreatedUtc,DateTime RetentionUntilUtc,ulong? TotalSizeBytes,string? ManifestSha256,string? LastOperationKind,string? LastOperationState,string? LastErrorCode,string StorageProvider,string Origin="manual");
public sealed record BackupItemSummary(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,string State,ulong? SizeBytes,string? Sha256,string? ErrorCode);
public sealed record BackupArtifactLease(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,string? DatabaseName);
public sealed record BackupOperationLease(Guid OperationId,Guid LeaseToken,Guid BackupId,Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,string Scope,string DocumentRoot,string StorageProvider,string? StorageEndpoint,string? StorageRegion,string? StorageBucket,string StoragePrefix,IReadOnlyList<BackupArtifactLease> Items,DateTime ExpiresUtc);
public sealed record BackupItemResult(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,ulong SizeBytes,string Sha256,string StorageKey,string State,string? ErrorCode);
public sealed record RestoreArtifactLease(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,string? DatabaseName,string? LoginName,ulong SizeBytes,string Sha256,string StorageKey);
public sealed record RestoreOperationLease(Guid OperationId,Guid LeaseToken,Guid BackupId,Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,string DocumentRoot,string ManifestSha256,string StorageProvider,string? StorageEndpoint,string? StorageRegion,string? StorageBucket,string StoragePrefix,IReadOnlyList<RestoreArtifactLease> Items,DateTime ExpiresUtc,Guid? ArtifactSiteId=null,Guid? ArtifactBackupId=null);

public sealed partial class MariaDbBackupStore(string connectionString)
{
    public async Task<IReadOnlyList<BackupSummary>?> ListAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth.Result!=AccountStateResult.Success)return auth.Result==AccountStateResult.Forbidden?null:throw new KeyNotFoundException();
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT b.backup_id,b.scope_kind,b.state,b.created_utc,b.retention_until_utc,b.total_size_bytes,b.manifest_sha256,
 o.operation_kind,o.state,o.error_code,b.storage_provider,b.origin
FROM hosting_backup_sets b
LEFT JOIN hosting_backup_operations o ON o.operation_id=(
 SELECT x.operation_id FROM hosting_backup_operations x WHERE x.backup_id=b.backup_id ORDER BY x.created_utc DESC,x.operation_id DESC LIMIT 1
)
WHERE b.site_id=@site AND b.state<>'deleted' ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 100";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        var result=new List<BackupSummary>();await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),DateTime.SpecifyKind(r.GetDateTime(3),DateTimeKind.Utc),DateTime.SpecifyKind(r.GetDateTime(4),DateTimeKind.Utc),r.IsDBNull(5)?null:r.GetUInt64(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.IsDBNull(8)?null:r.GetString(8),r.IsDBNull(9)?null:r.GetString(9),r.GetString(10),r.GetString(11)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<IReadOnlyList<BackupItemSummary>?> ListItemsAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth.Result!=AccountStateResult.Success)return auth.Result==AccountStateResult.Forbidden?null:throw new KeyNotFoundException();
        await using(var own=conn.CreateCommand()){own.Transaction=tx;own.CommandText="SELECT backup_id FROM hosting_backup_sets WHERE backup_id=@backup AND site_id=@site";own.Parameters.AddWithValue("@backup",backupId.ToString("D"));own.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await own.ExecuteScalarAsync(token) is null)throw new KeyNotFoundException();}
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT item_id,item_kind,database_id,engine,state,size_bytes,sha256,error_code FROM hosting_backup_items WHERE backup_id=@backup ORDER BY item_kind,item_id";cmd.Parameters.AddWithValue("@backup",backupId.ToString("D"));
        var result=new List<BackupItemSummary>();await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:Guid.Parse(r.GetString(2)),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetUInt64(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<(AccountStateResult Result,Guid BackupId,Guid OperationId)> RequestCreateAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,string? scope,int retentionDays,CancellationToken token=default)
    {
        if(scope is not ("files" or "databases" or "full")||retentionDays is <1 or >90)throw new ArgumentException("Invalid backup request.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth.Result!=AccountStateResult.Success)return(auth.Result,Guid.Empty,Guid.Empty);
        var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenantId,siteId,token);
        if(quota is not null&&!await MariaDbHostingQuota.CanAddBackupAsync(conn,tx,siteId,quota,retentionDays,token))
            return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);
        var storage=await ReadStorageAsync(conn,tx,auth.ServerId!,token);
        await using(var active=conn.CreateCommand()){active.Transaction=tx;active.CommandText="SELECT COUNT(*) FROM hosting_backup_operations WHERE site_id=@site AND operation_kind='create' AND state IN('queued','leased')";active.Parameters.AddWithValue("@site",siteId.ToString("D"));if(Convert.ToInt64(await active.ExecuteScalarAsync(token))!=0)return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);}
        var backupId=Guid.NewGuid();var operationId=Guid.NewGuid();
        await using(var set=conn.CreateCommand()){set.Transaction=tx;set.CommandText=@"INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,storage_provider,storage_endpoint,storage_region,storage_bucket,storage_prefix,state,created_utc,retention_until_utc)
VALUES(@backup,@site,@actor,@scope,@provider,@endpoint,@region,@bucket,@prefix,'queued',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @days DAY))";set.Parameters.AddWithValue("@backup",backupId.ToString("D"));set.Parameters.AddWithValue("@site",siteId.ToString("D"));set.Parameters.AddWithValue("@actor",accountId.ToString("D"));set.Parameters.AddWithValue("@scope",scope);set.Parameters.AddWithValue("@provider",storage.Provider);set.Parameters.AddWithValue("@endpoint",(object?)storage.Endpoint??DBNull.Value);set.Parameters.AddWithValue("@region",(object?)storage.Region??DBNull.Value);set.Parameters.AddWithValue("@bucket",(object?)storage.Bucket??DBNull.Value);set.Parameters.AddWithValue("@prefix",storage.Prefix);set.Parameters.AddWithValue("@days",retentionDays);await set.ExecuteNonQueryAsync(token);}
        if(scope is "files" or "full"){await using var item=conn.CreateCommand();item.Transaction=tx;item.CommandText="INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state) VALUES(@item,@backup,'files','queued')";item.Parameters.AddWithValue("@item",Guid.NewGuid().ToString("D"));item.Parameters.AddWithValue("@backup",backupId.ToString("D"));await item.ExecuteNonQueryAsync(token);}
        if(scope is "databases" or "full"){
            await using var db=conn.CreateCommand();db.Transaction=tx;db.CommandText="SELECT database_id,engine FROM website_databases WHERE site_id=@site AND state='ready' ORDER BY database_id";db.Parameters.AddWithValue("@site",siteId.ToString("D"));
            var databases=new List<(Guid Id,string Engine)>();await using(var r=await db.ExecuteReaderAsync(token))while(await r.ReadAsync(token))databases.Add((Guid.Parse(r.GetString(0)),r.GetString(1)));
            if(scope=="databases"&&databases.Count==0)return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);
            foreach(var d in databases){await using var item=conn.CreateCommand();item.Transaction=tx;item.CommandText="INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,database_id,engine,state) VALUES(@item,@backup,'database',@db,@engine,'queued')";item.Parameters.AddWithValue("@item",Guid.NewGuid().ToString("D"));item.Parameters.AddWithValue("@backup",backupId.ToString("D"));item.Parameters.AddWithValue("@db",d.Id.ToString("D"));item.Parameters.AddWithValue("@engine",d.Engine);await item.ExecuteNonQueryAsync(token);}
        }
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@backup,@site,@actor,'create','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@backup",backupId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));op.Parameters.AddWithValue("@actor",accountId.ToString("D"));await op.ExecuteNonQueryAsync(token);}
        await AuditAsync(conn,tx,accountId,"backup.create.requested",backupId.ToString("D"),operationId,token);await tx.CommitAsync(token);return(AccountStateResult.Success,backupId,operationId);
    }

    public async Task<BackupOperationLease?> TryClaimAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        Guid opId,backupId,siteId;Guid? subscriptionId;int storageLayoutVersion;string scope,documentRoot,storageProvider,storagePrefix;string? storageEndpoint,storageRegion,storageBucket;
        await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText=@"SELECT o.operation_id,b.backup_id,b.site_id,w.subscription_id,w.storage_layout_version,b.scope_kind,s.document_root,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix
FROM hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id AND b.state='queued'
JOIN hosting_websites w ON w.site_id=b.site_id AND w.server_id=@server
JOIN website_hosting_settings s ON s.site_id=w.site_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE o.operation_kind='create' AND o.state='queued'
AND (w.subscription_id IS NULL OR (sub.status='active' AND sub.starts_utc<=UTC_TIMESTAMP(6) AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=w.server_id))
ORDER BY o.created_utc,o.operation_id LIMIT 1 FOR UPDATE SKIP LOCKED";select.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;opId=Guid.Parse(r.GetString(0));backupId=Guid.Parse(r.GetString(1));siteId=Guid.Parse(r.GetString(2));subscriptionId=r.IsDBNull(3)?null:Guid.Parse(r.GetString(3));storageLayoutVersion=r.GetByte(4);scope=r.GetString(5);documentRoot=r.GetString(6);storageProvider=r.GetString(7);storageEndpoint=r.IsDBNull(8)?null:r.GetString(8);storageRegion=r.IsDBNull(9)?null:r.GetString(9);storageBucket=r.IsDBNull(10)?null:r.GetString(10);storagePrefix=r.GetString(11);}
        var items=new List<BackupArtifactLease>();await using(var itemCmd=conn.CreateCommand()){itemCmd.Transaction=tx;itemCmd.CommandText=@"SELECT i.item_id,i.item_kind,i.database_id,i.engine,d.database_name
FROM hosting_backup_items i
LEFT JOIN website_databases d ON d.database_id=i.database_id
WHERE i.backup_id=@backup ORDER BY i.item_kind,i.item_id";itemCmd.Parameters.AddWithValue("@backup",backupId.ToString("D"));await using var r=await itemCmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))items.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:Guid.Parse(r.GetString(2)),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4)));}
        var lease = Guid.NewGuid();
        await using (var updateOperation = conn.CreateCommand())
        {
            updateOperation.Transaction = tx;
            updateOperation.CommandText = @"UPDATE hosting_backup_operations
SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 MINUTE)
WHERE operation_id=@op AND state='queued'";
            updateOperation.Parameters.AddWithValue("@lease", lease.ToString("D"));
            updateOperation.Parameters.AddWithValue("@op", opId.ToString("D"));
            if (await updateOperation.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await using (var updateBackup = conn.CreateCommand())
        {
            updateBackup.Transaction = tx;
            updateBackup.CommandText = "UPDATE hosting_backup_sets SET state='running' WHERE backup_id=@backup AND state='queued'";
            updateBackup.Parameters.AddWithValue("@backup", backupId.ToString("D"));
            if (await updateBackup.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await using var expiry=conn.CreateCommand();expiry.Transaction=tx;expiry.CommandText="SELECT lease_until_utc FROM hosting_backup_operations WHERE operation_id=@op";expiry.Parameters.AddWithValue("@op",opId.ToString("D"));var expires=DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token)??throw new InvalidOperationException("Missing backup lease expiry.")),DateTimeKind.Utc);await tx.CommitAsync(token);return new(opId,lease,backupId,siteId,subscriptionId,storageLayoutVersion,scope,documentRoot,storageProvider,storageEndpoint,storageRegion,storageBucket,storagePrefix,items,expires);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,IReadOnlyList<BackupItemResult> items,ulong totalSize,string manifestSha256,bool success,string? errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty||items is null||items.Count>101||!ValidSha(manifestSha256))return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        Guid backupId;await using(var verify=conn.CreateCommand()){verify.Transaction=tx;verify.CommandText=@"SELECT b.backup_id FROM hosting_backup_operations o JOIN hosting_backup_sets b ON b.backup_id=o.backup_id JOIN hosting_websites w ON w.site_id=b.site_id WHERE o.operation_id=@op AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server FOR UPDATE";verify.Parameters.AddWithValue("@op",operationId.ToString("D"));verify.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));verify.Parameters.AddWithValue("@server",identity.ServerId);var v=await verify.ExecuteScalarAsync(token) as string;if(v is null)return false;backupId=Guid.Parse(v);}
        var expectedItems=new HashSet<Guid>();await using(var expected=conn.CreateCommand()){expected.Transaction=tx;expected.CommandText="SELECT item_id FROM hosting_backup_items WHERE backup_id=@backup FOR UPDATE";expected.Parameters.AddWithValue("@backup",backupId.ToString("D"));await using var r=await expected.ExecuteReaderAsync(token);while(await r.ReadAsync(token))expectedItems.Add(Guid.Parse(r.GetString(0)));}
        if(expectedItems.Count==0||items.Count!=expectedItems.Count||items.Select(x=>x.ItemId).Distinct().Count()!=items.Count||items.Any(x=>!expectedItems.Contains(x.ItemId)))return false;
        if(success&&items.Any(x=>x.State!="succeeded"||x.ErrorCode is not null))return false;
        foreach(var item in items){if(item.ItemId==Guid.Empty||item.SizeBytes>1099511627776UL||!ValidSha(item.Sha256)||!ValidStorage(item.StorageKey)||item.State is not ("succeeded" or "failed"))return false;await using var u=conn.CreateCommand();u.Transaction=tx;u.CommandText="UPDATE hosting_backup_items SET state=@state,size_bytes=@size,sha256=@sha,storage_key=@storage,error_code=@error WHERE item_id=@item AND backup_id=@backup";u.Parameters.AddWithValue("@state",item.State);u.Parameters.AddWithValue("@size",item.SizeBytes);u.Parameters.AddWithValue("@sha",item.Sha256);u.Parameters.AddWithValue("@storage",item.StorageKey);u.Parameters.AddWithValue("@error",(object?)item.ErrorCode??DBNull.Value);u.Parameters.AddWithValue("@item",item.ItemId.ToString("D"));u.Parameters.AddWithValue("@backup",backupId.ToString("D"));if(await u.ExecuteNonQueryAsync(token)!=1)return false;}
        await using var complete=conn.CreateCommand();complete.Transaction=tx;complete.CommandText=@"UPDATE hosting_backup_operations o JOIN hosting_backup_sets b ON b.backup_id=o.backup_id
SET o.state=@opState,o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=UTC_TIMESTAMP(6),o.error_code=@error,
b.state=@backupState,b.completed_utc=CASE WHEN @ok=1 THEN UTC_TIMESTAMP(6) ELSE NULL END,b.total_size_bytes=@size,b.manifest_sha256=@manifest
WHERE o.operation_id=@op";complete.Parameters.AddWithValue("@opState",success?"succeeded":"needsAttention");complete.Parameters.AddWithValue("@backupState",success?"ready":"needsAttention");complete.Parameters.AddWithValue("@ok",success?1:0);complete.Parameters.AddWithValue("@error",(object?)errorCode??DBNull.Value);complete.Parameters.AddWithValue("@size",totalSize);complete.Parameters.AddWithValue("@manifest",manifestSha256);complete.Parameters.AddWithValue("@op",operationId.ToString("D"));await complete.ExecuteNonQueryAsync(token);if(!success)await CancelRestoresWaitingForAsync(conn,tx,backupId,token);await tx.CommitAsync(token);return true;
    }

    public async Task<(AccountStateResult Result,Guid OperationId)> RequestRestoreAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid backupId,CancellationToken token=default,string? components=null)
    {
        if(backupId==Guid.Empty||!ValidComponents(components))throw new ArgumentException("Invalid restore request.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var auth=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(auth.Result!=AccountStateResult.Success)return(auth.Result,Guid.Empty);
        await using(var backup=conn.CreateCommand()){backup.Transaction=tx;backup.CommandText=@"SELECT backup_id FROM hosting_backup_sets
WHERE backup_id=@backup AND site_id=@site AND state='ready' AND retention_until_utc>UTC_TIMESTAMP(6) AND manifest_sha256 IS NOT NULL FOR UPDATE";backup.Parameters.AddWithValue("@backup",backupId.ToString("D"));backup.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await backup.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,Guid.Empty);}
        await using(var bad=conn.CreateCommand()){bad.Transaction=tx;bad.CommandText="SELECT COUNT(*) FROM hosting_backup_items WHERE backup_id=@backup AND (state<>'succeeded' OR sha256 IS NULL OR storage_key IS NULL OR size_bytes IS NULL)";bad.Parameters.AddWithValue("@backup",backupId.ToString("D"));if(Convert.ToInt64(await bad.ExecuteScalarAsync(token))!=0)return(AccountStateResult.Conflict,Guid.Empty);}
        if(components is not null){await using var has=conn.CreateCommand();has.Transaction=tx;has.CommandText="SELECT COUNT(*) FROM hosting_backup_items WHERE backup_id=@backup AND item_kind=@kind";has.Parameters.AddWithValue("@backup",backupId.ToString("D"));has.Parameters.AddWithValue("@kind",ItemKindOf(components));if(Convert.ToInt64(await has.ExecuteScalarAsync(token))==0)return(AccountStateResult.Conflict,Guid.Empty);}
        var operationId=Guid.NewGuid();
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,restore_components,state,created_utc) VALUES(@op,@backup,@site,@actor,'restore',@components,'queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@components",(object?)components??DBNull.Value);op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@backup",backupId.ToString("D"));op.Parameters.AddWithValue("@site",siteId.ToString("D"));op.Parameters.AddWithValue("@actor",accountId.ToString("D"));try{await op.ExecuteNonQueryAsync(token);}catch(MySqlException ex) when(ex.Number==1062){return(AccountStateResult.Conflict,Guid.Empty);}}
        await AuditAsync(conn,tx,accountId,"backup.restore.requested",backupId.ToString("D"),operationId,token);await tx.CommitAsync(token);return(AccountStateResult.Success,operationId);
    }

    public async Task<RestoreOperationLease?> TryClaimRestoreAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using(var stale=MariaDbConnections.Create(connectionString)){await stale.OpenAsync(token);await using var staleTx=await stale.BeginTransactionAsync(token);await CancelStalledRestoresAsync(stale,staleTx,token);await staleTx.CommitAsync(token);}
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        Guid opId,backupId,siteId;Guid? artifactSiteId,artifactBackupId;Guid? subscriptionId;int storageLayoutVersion;string documentRoot,manifest,storageProvider,storagePrefix;string? components;string? storageEndpoint,storageRegion,storageBucket;
        await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText=@"SELECT o.operation_id,o.restore_components,b.backup_id,b.site_id,w.subscription_id,w.storage_layout_version,s.document_root,b.manifest_sha256,b.storage_provider,b.storage_endpoint,b.storage_region,b.storage_bucket,b.storage_prefix,b.artifact_site_id,b.artifact_backup_id
FROM hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6)
JOIN hosting_websites w ON w.site_id=b.site_id AND w.server_id=@server
JOIN website_hosting_settings s ON s.site_id=w.site_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE o.operation_kind='restore' AND o.state='queued'
AND (o.requires_backup_id IS NULL OR EXISTS(SELECT 1 FROM hosting_backup_sets snap WHERE snap.backup_id=o.requires_backup_id AND snap.state='ready'))
AND (w.subscription_id IS NULL OR (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6) AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=w.server_id))
ORDER BY o.created_utc,o.operation_id LIMIT 1 FOR UPDATE SKIP LOCKED";select.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;opId=Guid.Parse(r.GetString(0));components=r.IsDBNull(1)?null:r.GetString(1);backupId=Guid.Parse(r.GetString(2));siteId=Guid.Parse(r.GetString(3));subscriptionId=r.IsDBNull(4)?null:Guid.Parse(r.GetString(4));storageLayoutVersion=r.GetByte(5);documentRoot=r.GetString(6);manifest=r.GetString(7);storageProvider=r.GetString(8);storageEndpoint=r.IsDBNull(9)?null:r.GetString(9);storageRegion=r.IsDBNull(10)?null:r.GetString(10);storageBucket=r.IsDBNull(11)?null:r.GetString(11);storagePrefix=r.GetString(12);artifactSiteId=r.IsDBNull(13)?null:Guid.Parse(r.GetString(13));artifactBackupId=r.IsDBNull(14)?null:Guid.Parse(r.GetString(14));}
        var items=new List<RestoreArtifactLease>();await using(var item=conn.CreateCommand()){item.Transaction=tx;item.CommandText=@"SELECT i.item_id,i.item_kind,i.database_id,i.engine,d.database_name,d.login_name,i.size_bytes,i.sha256,i.storage_key
FROM hosting_backup_items i LEFT JOIN website_databases d ON d.database_id=i.database_id
WHERE i.backup_id=@backup AND i.state='succeeded' AND (@kind IS NULL OR i.item_kind=@kind) ORDER BY i.item_kind,i.item_id";item.Parameters.AddWithValue("@backup",backupId.ToString("D"));item.Parameters.AddWithValue("@kind",components is null?DBNull.Value:ItemKindOf(components));await using var r=await item.ExecuteReaderAsync(token);while(await r.ReadAsync(token))items.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:Guid.Parse(r.GetString(2)),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetUInt64(6),r.GetString(7),r.GetString(8)));}
        if(items.Count==0)return null;
        var lease=Guid.NewGuid();await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE hosting_backup_operations SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 60 MINUTE),error_code=NULL WHERE operation_id=@op AND state='queued'";update.Parameters.AddWithValue("@lease",lease.ToString("D"));update.Parameters.AddWithValue("@op",opId.ToString("D"));if(await update.ExecuteNonQueryAsync(token)!=1)return null;}
        await using var expiry=conn.CreateCommand();expiry.Transaction=tx;expiry.CommandText="SELECT lease_until_utc FROM hosting_backup_operations WHERE operation_id=@op";expiry.Parameters.AddWithValue("@op",opId.ToString("D"));var expires=DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token)??throw new InvalidOperationException("Missing restore lease expiry.")),DateTimeKind.Utc);await tx.CommitAsync(token);return new(opId,lease,backupId,siteId,subscriptionId,storageLayoutVersion,documentRoot,manifest,storageProvider,storageEndpoint,storageRegion,storageBucket,storagePrefix,items,expires,artifactSiteId,artifactBackupId);
    }

    public async Task<bool> CompleteRestoreAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,bool success,string? errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty)return false;
        if(errorCode is not null&&(errorCode.Length is <1 or >64||!errorCode.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')))return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText=@"UPDATE hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id JOIN hosting_websites w ON w.site_id=b.site_id
SET o.state=@state,o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=CASE WHEN @ok=1 THEN UTC_TIMESTAMP(6) ELSE NULL END,o.error_code=@error
WHERE o.operation_id=@op AND o.operation_kind='restore' AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        update.Parameters.AddWithValue("@state",success?"succeeded":"needsAttention");update.Parameters.AddWithValue("@ok",success?1:0);update.Parameters.AddWithValue("@error",(object?)errorCode??DBNull.Value);update.Parameters.AddWithValue("@op",operationId.ToString("D"));update.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));update.Parameters.AddWithValue("@server",identity.ServerId);if(await update.ExecuteNonQueryAsync(token)!=1)return false;await tx.CommitAsync(token);return true;
    }

    // Restore components: null = everything in the backup, otherwise only the files or only the databases.
    internal static bool ValidComponents(string? components)=>components is null or "files" or "databases";
    internal static string ItemKindOf(string components)=>components=="files"?"files":"database";

    private sealed record StorageSnapshot(string Provider,string? Endpoint,string? Region,string? Bucket,string Prefix);
    private static async Task<StorageSnapshot> ReadStorageAsync(MySqlConnection conn,MySqlTransaction tx,string serverId,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT provider,endpoint_url,region_name,bucket_name,object_prefix FROM server_backup_storage WHERE server_id=@server AND enabled=1";cmd.Parameters.AddWithValue("@server",serverId);
        await using var r=await cmd.ExecuteReaderAsync(token);
        if(!await r.ReadAsync(token))return new("local",null,null,null,"esc-hosting");
        return new(r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4));
    }

    private static async Task<(AccountStateResult Result,string? ServerId)> AuthorizeSiteAsync(MySqlConnection conn,MySqlTransaction tx,Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(tenantId)||tenantId.Length>128||siteId==Guid.Empty)return(AccountStateResult.Forbidden,null);
        await using var account=conn.CreateCommand();account.Transaction=tx;account.CommandText="SELECT role_name FROM panel_accounts WHERE account_id=@a AND enabled=1 FOR UPDATE";account.Parameters.AddWithValue("@a",accountId.ToString("D"));var role=await account.ExecuteScalarAsync(token) as string;if(role is not ("Admin" or "Reseller" or "Customer"))return(AccountStateResult.Forbidden,null);
        await using var session=conn.CreateCommand();session.Transaction=tx;session.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";session.Parameters.AddWithValue("@a",accountId.ToString("D"));session.Parameters.AddWithValue("@s",sessionId.ToString("D"));if(await session.ExecuteScalarAsync(token) is null)return(AccountStateResult.Forbidden,null);
        if(role!="Admin"){await using var m=conn.CreateCommand();m.Transaction=tx;m.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@a AND tenant_id=@t FOR UPDATE";m.Parameters.AddWithValue("@a",accountId.ToString("D"));m.Parameters.AddWithValue("@t",tenantId);if(await m.ExecuteScalarAsync(token) is null)return(AccountStateResult.Forbidden,null);}
        await using var site=conn.CreateCommand();site.Transaction=tx;site.CommandText="SELECT w.server_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded' WHERE w.site_id=@site AND w.tenant_id=@tenant FOR UPDATE";site.Parameters.AddWithValue("@site",siteId.ToString("D"));site.Parameters.AddWithValue("@tenant",tenantId);var server=await site.ExecuteScalarAsync(token) as string;return server is null?(AccountStateResult.NotFound,null):(AccountStateResult.Success,server);
    }
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,Guid actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor.ToString("D"));a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static bool ValidSha(string value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit)&&value==value.ToUpperInvariant();
    private static bool ValidStorage(string value)=>value is {Length:>=1 and <=256}&&!value.Contains("..",StringComparison.Ordinal)&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '/' or '-' or '_' or '.');
}
