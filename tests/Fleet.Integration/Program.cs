using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

var db=Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE")??throw new Exception("Disposable database required.");
var options=new MySqlConnectionStringBuilder(db);
if(options.Server!="127.0.0.1"||options.Port!=23316||options.Database!="esc_panel_test"||Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB")!="1")
    throw new Exception("Fleet integration requires disposable localhost:23316/esc_panel_test.");
await new MariaDbMigrationRunner(db).ApplyAsync("db/migrations");
await new MariaDbMigrationRunner(db).ApplyAsync("db/migrations");
await using var conn=new MySqlConnection(db);await conn.OpenAsync();
async Task Sql(string sql,params (string Key,object Value)[] args)
{
    await using var cmd=conn.CreateCommand();cmd.CommandText=sql;
    foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value);
    await cmd.ExecuteNonQueryAsync();
}
void Assert(bool condition,string message){if(!condition)throw new Exception(message);}
var accounts=new MariaDbAccountStore(db);
var admin=await accounts.CreateAsync("fleet-admin-"+Guid.NewGuid().ToString("N"),"disposable-fleet-password-12345",PanelRole.Admin,"fleet-tests");
var session=Guid.NewGuid();Assert(await new MariaDbSessionStore(db).CreateAsync(admin,session,DateTime.UtcNow.AddMinutes(10)),"Session creation failed.");
var customer=await accounts.CreateAsync("fleet-customer-"+Guid.NewGuid().ToString("N"),"disposable-fleet-password-12345",PanelRole.Customer,"fleet-tests");
var customerSession=Guid.NewGuid();await new MariaDbSessionStore(db).CreateAsync(customer,customerSession,DateTime.UtcNow.AddMinutes(10));
var servers=new MariaDbWindowsServerStore(db);var telemetry=new MariaDbTelemetryStore(db);var agentStore=new MariaDbAgentStore(db);
var tenant="fleet-"+Guid.NewGuid().ToString("N");
await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Fleet test',UTC_TIMESTAMP(6))",("@t",tenant));
var ids=new[]{tenant+"-a",tenant+"-b",tenant+"-c"};
var pins=new[]{new string('A',64),new string('B',64),new string('C',64)};
for(var i=0;i<3;i++)
{
    Assert(await servers.RegisterAsync(admin,session,ids[i])==AccountStateResult.Success,"Register failed.");
    Assert(await servers.SetValidatedCertificateAsync(admin,session,ids[i],pins[i],DateTime.UtcNow.AddDays(5))==AccountStateResult.Success,"Enroll failed.");
    Assert(await servers.SetEnabledAsync(admin,session,ids[i],true)==AccountStateResult.Success,"Enable failed.");
    if(i<2)Assert(await servers.SetAssignmentAsync(admin,session,tenant,ids[i],true)==AccountStateResult.Success,"Assign failed.");
    Assert(await servers.SetPlacementPolicyAsync(admin,session,ids[i],"fleet",i==1,1,500,80,80)==AccountStateResult.Success,"Policy failed.");
}
var now=DateTimeOffset.UtcNow;
var healthy=new AgentTelemetry(new("synthetic",now,10,new(1000,900),new[]{new DiskSnapshot("C",2000,1500)}),new[]{new ServiceSnapshot("W3SVC","running"),new ServiceSnapshot("WAS","running")});
for(var i=0;i<3;i++)Assert(await telemetry.PutAuthenticatedAsync(new(ids[i],"windows",pins[i]),healthy),"Authenticated telemetry rejected.");
Assert(!await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[1]),healthy),"Cross-server telemetry accepted.");
await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[0]),healthy);
Assert((await servers.HistoryAsync(admin,session,ids[0],24))!.Count==1,"Minute samples not deduplicated.");
Assert(await servers.FleetAsync(customer,customerSession)is null,"Customer read fleet.");
Assert(await servers.SetPlacementPolicyAsync(customer,customerSession,ids[0],"x",false,1,0,80,80)==AccountStateResult.Forbidden,"Customer changed policy.");
Console.WriteLine("PASS authenticated telemetry, minute history and fleet RBAC");
var plan=Guid.NewGuid();
await Sql(@"INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
VALUES(@p,@code,'Fleet',20,10,10,10,10,10,1000,1000,1000,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@p",plan.ToString("D")),("@code",tenant));
async Task<Guid> Subscription()
{
    var id=Guid.NewGuid();await Sql("INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES(@s,@t,@p,'Fleet',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",("@s",id.ToString("D")),("@t",tenant),("@p",plan.ToString("D")));return id;
}
var queue=new MariaDbJobQueue(db);
QueueSiteRequest Request(Guid sub)=>new(tenant,admin.ToString("D"),"auto","windows","fleet-"+Guid.NewGuid().ToString("N"),new("f"+Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N")+".invalid",49377),sub);
var request=Request(await Subscription());
var first=await queue.EnqueueWebsiteAsync(request,admin,session);
var fleet=(await servers.FleetAsync(admin,session))!;
Assert(fleet.Single(s=>s.ServerId==ids[0]).ReservedSites==1,"Assigned ready server was not reserved.");
Assert((await queue.EnqueueWebsiteAsync(request,admin,session)).JobId==first.JobId,"Retry failed at capacity.");
try{await queue.EnqueueWebsiteAsync(Request(await Subscription()),admin,session);throw new Exception("Maintenance/unassigned server selected.");}catch(ServerNotAssignedException){}
await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,1,500,80,80);
var second=await queue.EnqueueWebsiteAsync(Request(await Subscription()),admin,session);
fleet=(await servers.FleetAsync(admin,session))!;Assert(fleet.Single(s=>s.ServerId==ids[1]).ReservedSites==1,"Fallback did not select server B.");
await servers.SetPlacementPolicyAsync(admin,session,ids[1],"fleet",false,2,500,80,80);
var concurrentRequests=new[]{Request(await Subscription()),Request(await Subscription())};
async Task<bool> Reserve(QueueSiteRequest r){try{await queue.EnqueueWebsiteAsync(r,admin,session);return true;}catch(ServerNotAssignedException){return false;}}
var attempts=await Task.WhenAll(concurrentRequests.Select(Reserve));Assert(attempts.Count(x=>x)==1,"Capacity oversubscribed under concurrent reservations.");
await servers.SetPlacementPolicyAsync(admin,session,ids[0],"fleet",true,5,500,80,80);
Assert((await queue.EnqueueWebsiteAsync(request,admin,session)).JobId==first.JobId,"Idempotent retry blocked by maintenance.");
Console.WriteLine("PASS placement assignment, maintenance, fallback, concurrent capacity and retry");
// Fixture a leased operation in each independent queue; no operating-system work is executed.
var site=first.JobId;var lease=Guid.NewGuid();var backup=Guid.NewGuid();var database=Guid.NewGuid();
await Sql("UPDATE provisioning_jobs SET state='leased',lease_token=@l,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE) WHERE job_id=@s",("@l",lease.ToString("D")),("@s",site.ToString("D")));
await Sql("INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'stop','leased',UUID(),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_file_operations(operation_id,site_id,actor_id,operation_kind,relative_path,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'list','.','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc) VALUES(@d,@s,@server,'mysql',@n,@n,10,'queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)); INSERT INTO database_operations(operation_id,database_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@d,@a,'create','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@d",database.ToString("D")),("@s",site.ToString("D")),("@server",ids[0]),("@n","db"+Guid.NewGuid().ToString("N")),("@a",admin.ToString("D")));
await Sql("INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,retention_until_utc) VALUES(@b,@s,@a,'files','running',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY)); INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@b,@s,@a,'create','leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@b",backup.ToString("D")),("@s",site.ToString("D")),("@a",admin.ToString("D")));
await Sql("INSERT INTO website_github_deploy_jobs(job_id,site_id,actor_id,state,idempotency_key,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@a,'leased',UUID(),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)); INSERT INTO website_retention_verifications(verification_id,site_id,backup_id,requested_by,state,created_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,@b,@a,'leased',UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)); INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,created_utc,updated_utc,lease_token,lease_until_utc) VALUES(UUID(),@s,'fleet.invalid','letsencrypt-staging','validating',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UUID(),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE))",("@s",site.ToString("D")),("@a",admin.ToString("D")),("@b",backup.ToString("D")));
var replacement=new string('D',64);
Assert(await servers.SetValidatedCertificateAsync(admin,session,ids[0],replacement,DateTime.UtcNow.AddDays(5))==AccountStateResult.Success,"Rotation failed.");
Assert(await agentStore.FindByCertificateAsync(pins[0])is null,"Revoked identity accepted.");
Assert(!await telemetry.PutAuthenticatedAsync(new(ids[0],"windows",pins[0]),healthy),"Revoked telemetry accepted.");
Assert(await servers.SetCertificateAsync(admin,session,ids[0],pins[0])==AccountStateResult.Conflict,"Revoked certificate re-enrolled.");
foreach(var (table,id) in new[]{("provisioning_jobs","job_id"),("website_operations","site_id"),("website_file_operations","site_id"),("website_github_deploy_jobs","site_id"),("website_retention_verifications","site_id"),("website_ssl_orders","site_id")})
{
    await using var cmd=conn.CreateCommand();cmd.CommandText=$"SELECT COUNT(*) FROM {table} WHERE {id}=@s AND state='needsAttention' AND lease_token IS NULL";cmd.Parameters.AddWithValue("@s",site.ToString("D"));Assert(Convert.ToInt64(await cmd.ExecuteScalarAsync())==1,"Queue not quarantined: "+table);
}
Assert((await servers.FleetAsync(admin,session))!.Single(s=>s.ServerId==ids[0]).Snapshot is null,"Rotation retained stale telemetry.");
Console.WriteLine("PASS certificate rotation, permanent revocation, telemetry reset and all queue quarantine");
var alerts=new MariaDbAlertStore(db);
await Sql("UPDATE server_telemetry SET received_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE server_id=@s",("@s",ids[1]));
await alerts.RefreshAsync();await alerts.RefreshAsync();
var active=(await alerts.ListAsync(admin,session))!.Where(a=>a.ServerId==ids[1]&&a.ResolvedUtc is null).ToArray();Assert(active.Length==1,"Alerts not deduplicated.");
Assert(await alerts.ListAsync(customer,customerSession)is null,"Customer read alerts.");
Assert(await alerts.AcknowledgeAsync(customer,customerSession,active[0].AlertId)==AccountStateResult.Forbidden,"Customer acknowledged alerts.");
Assert(await alerts.AcknowledgeAsync(admin,session,active[0].AlertId)==AccountStateResult.Success,"Acknowledgement failed.");
Assert(await alerts.AcknowledgeAsync(admin,session,active[0].AlertId)==AccountStateResult.Conflict,"Duplicate acknowledgement accepted.");
Console.WriteLine("PASS persistent alert deduplication, acknowledgement and RBAC; SMTP is not contacted");
// Source artifacts stay at their original storage identity during migration.
await Sql("UPDATE hosting_backup_sets SET state='ready',manifest_sha256=@sha,total_size_bytes=1 WHERE backup_id=@b; INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state,size_bytes,sha256,storage_key) VALUES(UUID(),@b,'files','succeeded',1,@sha,@key); UPDATE provisioning_jobs SET state='succeeded' WHERE job_id=@target",("@sha",new string('E',64)),("@b",backup.ToString("D")),("@key",site.ToString("N")+"/"+backup.ToString("N")+"/files.zip"),("@target",second.JobId.ToString("D")));
Guid targetSubscription;
await using(var sub=conn.CreateCommand()){sub.CommandText="SELECT subscription_id FROM hosting_websites WHERE site_id=@site";sub.Parameters.AddWithValue("@site",second.JobId.ToString("D"));targetSubscription=Guid.Parse((string)(await sub.ExecuteScalarAsync())!);}
// Shared storage metadata is synthetic; this test asserts DB contracts, not artifact downloads.
await Sql("UPDATE hosting_backup_sets SET storage_provider='s3',storage_bucket='fleet-test',storage_region='test-region' WHERE backup_id=@b",("@b",backup.ToString("D")));
var migrationStore=new MariaDbHostingMigrationStore(db);
var prepared=await migrationStore.PrepareAsync(admin,session,tenant,site,backup,targetSubscription,ids[1],"migration-staging","staging.invalid",49377);
Assert(prepared.Result==AccountStateResult.Success,"Migration preparation rejected.");
var migrationId=prepared.Prepared!.MigrationId;
Assert(await migrationStore.AttachTargetAsync(admin,session,migrationId,second.JobId)==AccountStateResult.Success,"Target attachment rejected.");
await migrationStore.AdvancePendingAsync();
var restore=await new MariaDbBackupStore(db).TryClaimRestoreAuthenticatedAsync(new(ids[1],"windows",pins[1]));
Assert(restore is not null&&restore.SiteId==second.JobId&&restore.ArtifactSiteId==site&&restore.ArtifactBackupId==backup,"Migration lost original artifact identity.");
Assert(await new MariaDbBackupStore(db).CompleteRestoreAuthenticatedAsync(new(ids[1],"windows",pins[1]),restore!.OperationId,restore.LeaseToken,true,null),"Synthetic restore completion rejected.");
await migrationStore.AdvancePendingAsync();
Assert((await migrationStore.ListAsync(admin,session))!.Single(m=>m.MigrationId==migrationId).State=="awaitingVerification","Migration completed without application verification.");
Assert(await migrationStore.VerifyTargetAsync(customer,customerSession,migrationId,"Application reviewed")==AccountStateResult.Forbidden,"Customer verified target.");
Assert(await migrationStore.VerifyTargetAsync(admin,session,migrationId,"Disposable fixture application verification")==AccountStateResult.Success,"Verification rejected.");
Assert(await migrationStore.RollbackAsync(admin,session,migrationId)==AccountStateResult.Success,"Rollback stop not queued.");
await Sql("UPDATE website_operations o JOIN hosting_migrations m ON m.rollback_operation_id=o.operation_id SET o.state='succeeded' WHERE m.migration_id=@id",("@id",migrationId.ToString("D")));
await migrationStore.AdvancePendingAsync();
Assert((await migrationStore.ListAsync(admin,session))!.Single(m=>m.MigrationId==migrationId).State=="rolledBack","Rollback not verified.");
Console.WriteLine("PASS migration artifact provenance, application verification gate and source-preserving rollback contract");
return 0;
