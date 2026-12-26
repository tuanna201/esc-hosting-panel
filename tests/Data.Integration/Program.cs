using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;
var connectionString = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE");
if (string.IsNullOrEmpty(connectionString)) { Console.Error.WriteLine("Set ESC_PANEL_TEST_DATABASE to a disposable test database."); return 2; }
var options = new MySqlConnectionStringBuilder(connectionString);
var allowedPort = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_PORT") == "23317" ? 23317u : 23316u;
if (options.Server != "127.0.0.1" || options.Database != "esc_panel_test" || options.Port != allowedPort) { Console.Error.WriteLine($"Integration tests require 127.0.0.1:{allowedPort}/esc_panel_test."); return 2; }
var migrations = new MariaDbMigrationRunner(connectionString);
var migrationPath = Path.Combine(Environment.CurrentDirectory, "db", "migrations");
await migrations.ApplyAsync(migrationPath);
await migrations.ApplyAsync(migrationPath);
Console.WriteLine("PASS migration apply and idempotent rerun");
var audit = new MariaDbAuditStore(connectionString);
var entry = new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, "test-actor", "test.audit", "test-target", "success", Guid.NewGuid());
await audit.AppendAsync(entry);
await using var conn = MariaDbConnections.Create(connectionString);
await conn.OpenAsync();
if (Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB") == "1") {
 await using var edit = conn.CreateCommand();
 edit.CommandText = "SELECT checksum FROM schema_migrations WHERE migration_name='001_audit.sql'";
 var original = (string)(await edit.ExecuteScalarAsync() ?? throw new Exception("Migration missing."));
 try {
  edit.CommandText = "UPDATE schema_migrations SET checksum=@bad WHERE migration_name='001_audit.sql'";
  edit.Parameters.AddWithValue("@bad", new string('0',64)); await edit.ExecuteNonQueryAsync();
  var rejected = false; try { await migrations.ApplyAsync(migrationPath); } catch (InvalidOperationException) { rejected = true; }
  if (!rejected) throw new Exception("Changed migration checksum accepted.");
 } finally { edit.Parameters.Clear(); edit.CommandText = "UPDATE schema_migrations SET checksum=@original WHERE migration_name='001_audit.sql'"; edit.Parameters.AddWithValue("@original", original); await edit.ExecuteNonQueryAsync(); }
 try {
  edit.Parameters.Clear(); edit.CommandText = "UPDATE schema_migrations SET state='applying' WHERE migration_name='001_audit.sql'"; await edit.ExecuteNonQueryAsync();
  var rejected = false; try { await migrations.ApplyAsync(migrationPath); } catch (InvalidOperationException) { rejected = true; }
  if (!rejected) throw new Exception("Interrupted migration accepted.");
 } finally { edit.CommandText = "UPDATE schema_migrations SET state='completed' WHERE migration_name='001_audit.sql'"; await edit.ExecuteNonQueryAsync(); }
 edit.Parameters.Clear();edit.CommandText="SELECT migration_name,execution_checksum FROM schema_migration_variants ORDER BY migration_name LIMIT 1";
 string variantName,variantHash;
 await using(var variant=await edit.ExecuteReaderAsync()){if(!await variant.ReadAsync())throw new Exception("Compatible DDL was not tracked.");variantName=variant.GetString(0);variantHash=variant.GetString(1);}
 try {
  edit.Parameters.Clear();edit.CommandText="UPDATE schema_migration_variants SET execution_checksum=@bad WHERE migration_name=@name";edit.Parameters.AddWithValue("@bad",new string('0',64));edit.Parameters.AddWithValue("@name",variantName);await edit.ExecuteNonQueryAsync();
  var rejected=false;try{await migrations.ApplyAsync(migrationPath);}catch(InvalidOperationException){rejected=true;}
  if(!rejected)throw new Exception("Changed execution variant accepted.");
 } finally {
  edit.Parameters.Clear();edit.CommandText="UPDATE schema_migration_variants SET execution_checksum=@hash WHERE migration_name=@name";edit.Parameters.AddWithValue("@hash",variantHash);edit.Parameters.AddWithValue("@name",variantName);await edit.ExecuteNonQueryAsync();
 }
 Console.WriteLine("PASS immutable original and execution-variant checksums");
 Console.WriteLine("PASS migration checksum and interrupted-step safeguards");
}
await using var read = conn.CreateCommand();
read.CommandText = "SELECT actor_id, action_name, target_id, outcome, correlation_id FROM audit_events WHERE event_id=@id";
read.Parameters.AddWithValue("@id", entry.EventId.ToString("D"));
await using (var rows = await read.ExecuteReaderAsync())
{
    if (!await rows.ReadAsync() || rows.GetString(0) != entry.ActorId || rows.GetString(1) != entry.Action || rows.GetString(2) != entry.TargetId || rows.GetString(3) != entry.Outcome || rows.GetGuid(4) != entry.CorrelationId) throw new Exception("Audit readback mismatch.");
}
try { await audit.AppendAsync(entry); throw new Exception("Duplicate event unexpectedly accepted."); }
catch (MySqlException ex) when (ex.Number == 1062) { }
Console.WriteLine("PASS MariaDB audit insert, readback and duplicate rejection");
await using (var seed = conn.CreateCommand()) {
 seed.CommandText = "INSERT INTO hosting_servers (server_id,platform,enabled) VALUES ('server-a','windows',1),('server-b','windows',1); INSERT INTO tenant_servers (tenant_id,server_id) VALUES ('tenant-a','server-a'),('tenant-a','server-b')";
 await seed.ExecuteNonQueryAsync();
}
var queue = new MariaDbJobQueue(connectionString);
var request = new QueueSiteRequest("tenant-a", "actor-a", "server-a", "windows", "key-" + Guid.NewGuid().ToString("N"), new SiteRequest("demo", "demo.example.com", 80));
var attempts = await Task.WhenAll(queue.EnqueueSiteAsync(request), queue.EnqueueSiteAsync(request));
if (attempts[0].JobId != attempts[1].JobId || attempts.Count(x => !x.Existing) != 1) throw new Exception("Idempotent concurrent enqueue failed.");
try { await queue.EnqueueSiteAsync(request with { Site = new SiteRequest("other", "demo.example.com", 80) }); throw new Exception("Conflicting key accepted."); }
catch (IdempotencyConflictException) { }
try { await queue.EnqueueSiteAsync(request with { ServerId = "server-b" }); throw new Exception("Conflicting server accepted."); } catch (IdempotencyConflictException) { }
await using (var count = conn.CreateCommand()) {
 count.CommandText = "SELECT COUNT(*) FROM audit_events WHERE action_name='site.create.requested' AND target_id=@id";
 count.Parameters.AddWithValue("@id", attempts[0].JobId.ToString("D"));
 if (Convert.ToInt64(await count.ExecuteScalarAsync()) != 1) throw new Exception("Expected one job audit event.");
}
Console.WriteLine("PASS concurrent idempotency, conflict and transactional audit");
var leases = new MariaDbJobLeases(connectionString);
await using (var version = conn.CreateCommand()) {
 version.CommandText = "UPDATE provisioning_jobs SET schema_version=2 WHERE job_id=@id";
 version.Parameters.AddWithValue("@id", attempts[0].JobId.ToString("D"));
 await version.ExecuteNonQueryAsync();
 if (await leases.TryClaimAsync("server-a", "windows") is not null) throw new Exception("Unsupported job schema was claimed.");
 version.CommandText = "UPDATE provisioning_jobs SET schema_version=1 WHERE job_id=@id";
 await version.ExecuteNonQueryAsync();
}
Console.WriteLine("PASS unsupported job schema remains queued");
var claims = await Task.WhenAll(leases.TryClaimAsync("server-a", "windows"), leases.TryClaimAsync("server-a", "windows"));
var claimed = claims.Where(x => x is not null).ToArray();
if (claimed.Length != 1 || claimed[0]!.JobId != attempts[0].JobId) throw new Exception("Concurrent claim allowed duplicate execution.");
var lease = claimed[0]!;
if (await leases.CompleteAsync("server-a", lease.JobId, Guid.NewGuid(), true)) throw new Exception("Wrong lease token accepted.");
if (await leases.CompleteAsync("server-b", lease.JobId, lease.LeaseToken, true)) throw new Exception("Wrong server accepted.");
if (!await leases.CompleteAsync("server-a", lease.JobId, lease.LeaseToken, true)) throw new Exception("Valid completion rejected.");
if (await leases.CompleteAsync("server-a", lease.JobId, lease.LeaseToken, true)) throw new Exception("Completion replay accepted.");
var revokeJob = await queue.EnqueueSiteAsync(request with { IdempotencyKey = "revoke-" + Guid.NewGuid().ToString("N") });
var revokeLease = await leases.TryClaimAsync("server-a", "windows") ?? throw new Exception("Revoke test claim failed.");
if (revokeLease.JobId != revokeJob.JobId) throw new Exception("Unexpected revoke test claim.");
await using (var assignment = conn.CreateCommand()) {
 assignment.CommandText = "DELETE FROM tenant_servers WHERE tenant_id='tenant-a' AND server_id='server-a'";
 await assignment.ExecuteNonQueryAsync();
 if (await leases.CompleteAsync("server-a", revokeJob.JobId, revokeLease.LeaseToken, true)) throw new Exception("Success accepted after server assignment revoked.");
 if (!await leases.CompleteAsync("server-a", revokeJob.JobId, revokeLease.LeaseToken, false)) throw new Exception("Failure report rejected after server assignment revoked.");
 assignment.CommandText = "INSERT INTO tenant_servers (tenant_id,server_id) VALUES ('tenant-a','server-a')";
 await assignment.ExecuteNonQueryAsync();
}
var disabledJob = await queue.EnqueueSiteAsync(request with { IdempotencyKey = "disabled-" + Guid.NewGuid().ToString("N") });
var disabledLease = await leases.TryClaimAsync("server-a", "windows") ?? throw new Exception("Disabled server test claim failed.");
if (disabledLease.JobId != disabledJob.JobId) throw new Exception("Unexpected disabled server claim.");
await using (var server = conn.CreateCommand()) {
 server.CommandText = "UPDATE hosting_servers SET enabled=0 WHERE server_id='server-a'";
 await server.ExecuteNonQueryAsync();
 if (await leases.CompleteAsync("server-a", disabledJob.JobId, disabledLease.LeaseToken, true)) throw new Exception("Success accepted after server disabled.");
 if (!await leases.CompleteAsync("server-a", disabledJob.JobId, disabledLease.LeaseToken, false)) throw new Exception("Failure report rejected after server disabled.");
 server.CommandText = "UPDATE hosting_servers SET enabled=1 WHERE server_id='server-a'";
 await server.ExecuteNonQueryAsync();
}
Console.WriteLine("PASS revoked server assignment and disabled server reject success");
var afterComplete = await queue.EnqueueSiteAsync(request);
if (!afterComplete.Existing || afterComplete.State != "succeeded") throw new Exception("Retry returned stale job state.");
var expiresRequest = request with { IdempotencyKey = "expires-" + Guid.NewGuid().ToString("N") };
var expiresJob = await queue.EnqueueSiteAsync(expiresRequest);
var expiresLease = await leases.TryClaimAsync("server-a", "windows") ?? throw new Exception("Second claim failed.");
await using (var expire = conn.CreateCommand()) {
 expire.CommandText = "UPDATE provisioning_jobs SET lease_until_utc=DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 1 SECOND) WHERE job_id=@id";
 expire.Parameters.AddWithValue("@id", expiresJob.JobId.ToString("D")); await expire.ExecuteNonQueryAsync();
}
if (await leases.CompleteAsync("server-a", expiresLease.JobId, expiresLease.LeaseToken, true)) throw new Exception("Expired lease accepted.");
if (await leases.TryClaimAsync("server-a", "windows") is not null) throw new Exception("Expired lease was automatically replayed.");
if (!(await queue.GetRecentAsync("tenant-a")).Any(x => x.JobId == expiresJob.JobId && x.LeaseExpired)) throw new Exception("Expired lease not flagged.");
await using (var corrupt = conn.CreateCommand()) { corrupt.CommandText = "UPDATE provisioning_jobs SET lease_until_utc=NULL WHERE job_id=@id"; corrupt.Parameters.AddWithValue("@id", expiresJob.JobId.ToString("D")); await corrupt.ExecuteNonQueryAsync(); }
if (!(await queue.GetRecentAsync("tenant-a")).Any(x => x.JobId == expiresJob.JobId && x.LeaseExpired)) throw new Exception("Missing lease expiry not flagged.");
Console.WriteLine("PASS exclusive claim, lease identity, expiry and no automatic replay");

if (Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB") == "1")
{
    var rollbackRequest = request with { IdempotencyKey = "rollback-" + Guid.NewGuid().ToString("N") };
    await using var rename = conn.CreateCommand();
    rename.CommandText = "RENAME TABLE audit_events TO audit_events_test_hidden";
    await rename.ExecuteNonQueryAsync();
    try {
        try { await queue.EnqueueSiteAsync(rollbackRequest); throw new Exception("Queue accepted without audit table."); }
        catch (MySqlException ex) when (ex.Number == 1146) { }
        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM provisioning_jobs WHERE tenant_id=@tenant AND idempotency_key=@key";
        check.Parameters.AddWithValue("@tenant", rollbackRequest.TenantId);
        check.Parameters.AddWithValue("@key", rollbackRequest.IdempotencyKey);
        if (Convert.ToInt64(await check.ExecuteScalarAsync()) != 0) throw new Exception("Job survived failed audit insert.");
        var failUsername = "fail-" + Guid.NewGuid().ToString("N");
        try { await new MariaDbAccountStore(connectionString).CreateAsync(failUsername, "temporary-password-123", PanelRole.Customer, "test-actor"); throw new Exception("Account accepted without audit."); }
        catch (MySqlException ex) when (ex.Number == 1146) { }
        await using var accountCheck = conn.CreateCommand();
        accountCheck.CommandText = "SELECT COUNT(*) FROM panel_accounts WHERE username=@user";
        accountCheck.Parameters.AddWithValue("@user", failUsername);
        if (Convert.ToInt64(await accountCheck.ExecuteScalarAsync()) != 0) throw new Exception("Account survived failed audit insert.");
    }
    finally { rename.CommandText = "RENAME TABLE audit_events_test_hidden TO audit_events"; await rename.ExecuteNonQueryAsync(); }
    Console.WriteLine("PASS failed audit rolls back queued job and account");
}
var accounts = new MariaDbAccountStore(connectionString);
var username = "user-" + Guid.NewGuid().ToString("N");
const string testPassword = "temporary-test-password-1234";
var accountId = await accounts.CreateAsync(username, testPassword, PanelRole.Customer, "integration-test");
var verified = await accounts.VerifyAsync(username, testPassword);
if (verified?.Id != accountId || verified.Role != PanelRole.Customer || verified.PasswordNeedsRehash) throw new Exception("Account verification failed.");
if (await accounts.VerifyAsync(username, "incorrect-password") is not null || await accounts.VerifyAsync("missing-user", testPassword) is not null) throw new Exception("Incorrect credentials accepted.");
await using (var query = conn.CreateCommand()) {
 query.CommandText = "SELECT password_hash FROM panel_accounts WHERE account_id=@id";
 query.Parameters.AddWithValue("@id", accountId.ToString("D"));
 var stored = (string?)await query.ExecuteScalarAsync();
 if (stored is null || stored == testPassword || stored.Contains(testPassword, StringComparison.Ordinal)) throw new Exception("Password stored in plaintext.");
}
await using (var membership = conn.CreateCommand()) {
 membership.CommandText = "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@id,'tenant-a')";
 membership.Parameters.AddWithValue("@id", accountId.ToString("D"));
 await membership.ExecuteNonQueryAsync();
}
var principals = new MariaDbPrincipalStore(connectionString);
var principal = await principals.LoadAsync(accountId);
if (!AccessControl.CanAccess(principal, PanelPermission.SiteManage, "tenant-a") || AccessControl.CanAccess(principal, PanelPermission.SiteManage, "tenant-b") || AccessControl.CanAccess(principal, PanelPermission.ServerManage)) throw new Exception("Membership scope failed.");
var scopedRequest = new QueueSiteRequest("tenant-a", accountId.ToString("D"), "server-a", "windows", "scoped-" + Guid.NewGuid().ToString("N"), new SiteRequest("scoped", "scoped.example.com", 80));
var scopedJob = await queue.EnqueueAuthorizedSiteAsync(scopedRequest, accountId);
if ((await queue.EnqueueAuthorizedSiteAsync(scopedRequest, accountId)).JobId != scopedJob.JobId) throw new Exception("Authorized retry failed.");
try { await queue.EnqueueAuthorizedSiteAsync(scopedRequest with { ActorId = Guid.NewGuid().ToString("D") }, accountId); throw new Exception("Spoofed actor accepted."); } catch (AuthorizationRevokedException) { }
await using (var revoke = conn.CreateCommand()) {
 revoke.CommandText = "DELETE FROM account_tenants WHERE account_id=@id AND tenant_id='tenant-a'";
 revoke.Parameters.AddWithValue("@id", accountId.ToString("D")); await revoke.ExecuteNonQueryAsync();
}
try { await queue.EnqueueAuthorizedSiteAsync(scopedRequest, accountId); throw new Exception("Revoked membership retry accepted."); } catch (AuthorizationRevokedException) { }
await using (var restore = conn.CreateCommand()) {
 restore.CommandText = "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@id,'tenant-a')";
 restore.Parameters.AddWithValue("@id", accountId.ToString("D")); await restore.ExecuteNonQueryAsync();
}
await using (var concurrent = await conn.BeginTransactionAsync()) {
 await using var change = conn.CreateCommand(); change.Transaction = concurrent;
 change.CommandText = "UPDATE panel_accounts SET enabled=0 WHERE account_id=@id"; change.Parameters.AddWithValue("@id", accountId.ToString("D")); await change.ExecuteNonQueryAsync();
 var pending = queue.EnqueueAuthorizedSiteAsync(scopedRequest with { IdempotencyKey = "race-" + Guid.NewGuid().ToString("N") }, accountId);
 await Task.Delay(250);
 if (pending.IsCompleted) throw new Exception("Authorization did not wait for account lock.");
 await concurrent.CommitAsync();
 try { await pending; throw new Exception("Concurrently disabled account accepted."); } catch (AuthorizationRevokedException) { }
}
try { await queue.EnqueueAuthorizedSiteAsync(scopedRequest, accountId); throw new Exception("Disabled account retry accepted."); } catch (AuthorizationRevokedException) { }
var scopedLease = await leases.TryClaimAsync("server-a", "windows") ?? throw new Exception("Scoped test job not claimable.");
if (scopedLease.JobId != scopedJob.JobId || !await leases.CompleteAsync("server-a", scopedLease.JobId, scopedLease.LeaseToken, true)) throw new Exception("Scoped test cleanup failed.");
Console.WriteLine("PASS transactional authorization and concurrent revocation");
await using (var disable = conn.CreateCommand()) {
 disable.CommandText = "UPDATE panel_accounts SET enabled=0 WHERE account_id=@id";
 disable.Parameters.AddWithValue("@id", accountId.ToString("D"));
 await disable.ExecuteNonQueryAsync();
}
if (await accounts.VerifyAsync(username, testPassword) is not null || await principals.LoadAsync(accountId) is not null) throw new Exception("Disabled account accepted.");
await using (var malformedRole = conn.CreateCommand()) {
 malformedRole.CommandText = "UPDATE panel_accounts SET enabled=1, role_name='0' WHERE account_id=@id";
 malformedRole.Parameters.AddWithValue("@id", accountId.ToString("D"));
 await malformedRole.ExecuteNonQueryAsync();
}
if (await accounts.VerifyAsync(username, testPassword) is not null) throw new Exception("Numeric role accepted.");
Console.WriteLine("PASS account hash, login rejection, disabled account and invalid role");
if (Environment.GetEnvironmentVariable("ESC_PANEL_TEST_AUTH_FIXTURE") == "1")
{
 var fixtureId = await accounts.CreateAsync("auth-test", "temporary-test-password-1234", PanelRole.Customer, "integration-test");
 await accounts.CreateAsync("admin-test", "temporary-test-password-1234", PanelRole.Admin, "integration-test");
 await using var fixtureMembership = conn.CreateCommand();
 fixtureMembership.CommandText = "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@id,'tenant-a')";
 fixtureMembership.Parameters.AddWithValue("@id", fixtureId.ToString("D"));
 await fixtureMembership.ExecuteNonQueryAsync();
 await using var fixturePlan = conn.CreateCommand();
 fixturePlan.CommandText = """
 INSERT INTO panel_tenants (tenant_id,display_name,created_utc)
 VALUES ('tenant-a','Auth smoke',UTC_TIMESTAMP(6))
 ON DUPLICATE KEY UPDATE tenant_id=VALUES(tenant_id);
 UPDATE hosting_servers SET agent_cert_sha256=@fixturePin WHERE server_id='server-b';
 INSERT INTO hosting_service_plans
 (plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,
  max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,
  disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,
  cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES ('3bdde8e8-be92-4a8a-8ccc-9c63d1b5db31','auth-smoke','Auth smoke',4,4,4,4,4,4,1000,1000,1000,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 INSERT INTO hosting_subscriptions
 (subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc)
 VALUES ('849a67e5-6fa4-4021-b2e8-62b4b8ff5328','tenant-a','3bdde8e8-be92-4a8a-8ccc-9c63d1b5db31','Auth smoke',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 """;
 // Reserve server-b for the auth smoke so its queued jobs are not visible
 // to the mTLS worker enrolled on server-a.
 fixturePlan.Parameters.AddWithValue("@fixturePin",
     Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
 await fixturePlan.ExecuteNonQueryAsync();
 Console.WriteLine("PASS local auth test fixture created");
}
// Admin-only bulk plan change: usage guard, dry-run, atomic apply, audit.
{
 var planStore = new MariaDbServicePlanStore(connectionString);
 var adminId = Guid.NewGuid(); var sessionId = Guid.NewGuid(); var customerId = Guid.NewGuid(); var customerSession = Guid.NewGuid();
 var small = Guid.NewGuid(); var large = Guid.NewGuid(); var disabled = Guid.NewGuid(); var subA = Guid.NewGuid(); var subB = Guid.NewGuid();
 await using var seedPlan = conn.CreateCommand();
 seedPlan.CommandText = """
 INSERT INTO panel_accounts (account_id,username,password_hash,role_name,enabled,created_utc) VALUES
  (@admin,'plan-admin','x','Admin',1,UTC_TIMESTAMP(6)),(@customer,'plan-customer','x','Customer',1,UTC_TIMESTAMP(6));
 INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc) VALUES
  (@adminSession,@admin,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@customerSession,@customer,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
 INSERT INTO panel_tenants (tenant_id,display_name,created_utc) VALUES ('plan-change-tenant','Plan change',UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE tenant_id=VALUES(tenant_id);
 INSERT INTO hosting_service_plans (plan_id,plan_code,display_name,enabled,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc) VALUES
  (@small,'pc-small','PC small',1,1,1,1,1,1,1,200,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
  (@large,'pc-large','PC large',1,5,5,5,5,5,5,5000,5000,500,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
  (@disabled,'pc-off','PC off',0,5,5,5,5,5,5,5000,5000,500,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 INSERT INTO hosting_subscriptions (subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES
  (@subA,'plan-change-tenant',@large,'pc-a',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
  (@subB,'plan-change-tenant',@large,'pc-b',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 """;
 foreach (var (n, v) in new[] { ("@admin", adminId), ("@adminSession", sessionId), ("@customer", customerId), ("@customerSession", customerSession), ("@small", small), ("@large", large), ("@disabled", disabled), ("@subA", subA), ("@subB", subB) })
  seedPlan.Parameters.AddWithValue(n, v.ToString("D"));
 await seedPlan.ExecuteNonQueryAsync();
 if (await planStore.ChangeSubscriptionPlansAsync(customerId, customerSession, small, [subA], false) is not null) throw new Exception("Non-admin plan change accepted.");
 var dry = await planStore.ChangeSubscriptionPlansAsync(adminId, sessionId, small, [subA, subB], true) ?? throw new Exception("Admin plan change forbidden.");
 if (dry.Single(x => x.SubscriptionId == subA).Outcome != "wouldChange") throw new Exception("Dry run did not report a change.");
 await using (var check = conn.CreateCommand()) { check.CommandText = "SELECT plan_id FROM hosting_subscriptions WHERE subscription_id=@id"; check.Parameters.AddWithValue("@id", subA.ToString("D")); if ((string)(await check.ExecuteScalarAsync())! != large.ToString("D")) throw new Exception("Dry run wrote a plan change."); }
 var applied = await planStore.ChangeSubscriptionPlansAsync(adminId, sessionId, small, [subA, subB, Guid.NewGuid()], false) ?? throw new Exception("Apply forbidden.");
 if (applied.Single(x => x.SubscriptionId == subA).Outcome != "changed") throw new Exception("Plan was not changed.");
 if (applied.Single(x => x.SubscriptionId == subB).Outcome != "changed") throw new Exception("Second subscription was not changed independently.");
 if (applied.Count(x => x.Outcome == "notFound") != 1) throw new Exception("Unknown subscription not reported.");
 if ((await planStore.ChangeSubscriptionPlansAsync(adminId, sessionId, disabled, [subA], false))![0].Outcome != "planUnavailable") throw new Exception("Disabled plan accepted.");
 if ((await planStore.ChangeSubscriptionPlansAsync(adminId, sessionId, small, [subA], false))![0].Outcome != "unchanged") throw new Exception("Same plan not reported unchanged.");
 await using (var audited = conn.CreateCommand()) { audited.CommandText = "SELECT COUNT(*) FROM audit_events WHERE action_name='hosting.subscription.plan.change' AND target_id=@id"; audited.Parameters.AddWithValue("@id", subA.ToString("D")); if (Convert.ToInt64(await audited.ExecuteScalarAsync()) != 1) throw new Exception("Plan change audit missing."); }
 Console.WriteLine("PASS admin-only bulk plan change: dry run, per-subscription results, unavailable plan and audit");
}
// Paced subscription removal: admin-only, one step per tick, IIS removal queued through the audited operation, data purge stays blocked.
{
 var removals = new MariaDbSubscriptionRemovalStore(connectionString);
 var adminId = Guid.NewGuid(); var sessionId = Guid.NewGuid(); var customerId = Guid.NewGuid(); var customerSession = Guid.NewGuid();
 var planId = Guid.NewGuid(); var empty = Guid.NewGuid(); var withSite = Guid.NewGuid(); var siteId = Guid.NewGuid();
 await using var seed = conn.CreateCommand();
 seed.CommandText = """
 INSERT INTO panel_accounts (account_id,username,password_hash,role_name,enabled,created_utc) VALUES
  (@admin,'removal-admin','x','Admin',1,UTC_TIMESTAMP(6)),(@customer,'removal-customer','x','Customer',1,UTC_TIMESTAMP(6));
 INSERT INTO panel_sessions (session_id,account_id,created_utc,expires_utc) VALUES
  (@adminSession,@admin,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@customerSession,@customer,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
 INSERT INTO panel_tenants (tenant_id,display_name,created_utc) VALUES ('removal-tenant','Removal',UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE tenant_id=VALUES(tenant_id);
 INSERT INTO hosting_service_plans (plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
  VALUES (@plan,'rm-plan','Removal plan',5,5,5,5,5,5,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 INSERT INTO hosting_subscriptions (subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES
  (@empty,'removal-tenant',@plan,'rm-empty',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
  (@withSite,'removal-tenant',@plan,'rm-site',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
 """;
 foreach (var (n, v) in new[] { ("@admin", adminId), ("@adminSession", sessionId), ("@customer", customerId), ("@customerSession", customerSession), ("@plan", planId), ("@empty", empty), ("@withSite", withSite) })
  seed.Parameters.AddWithValue(n, v.ToString("D"));
 await seed.ExecuteNonQueryAsync();
 if (await removals.RequestRemovalAsync(customerId, customerSession, [empty], TimeSpan.Zero) is not null) throw new Exception("Non-admin removal accepted.");
 var first = (await removals.RequestRemovalAsync(adminId, sessionId, [empty], TimeSpan.Zero))![0];
 if (first.Outcome != "requested") throw new Exception("Removal not requested.");
 if ((await removals.RequestRemovalAsync(adminId, sessionId, [empty], TimeSpan.Zero))![0].Outcome != "alreadyRemoving") throw new Exception("Duplicate removal accepted.");
 var servicePlansForRemoval = new MariaDbServicePlanStore(connectionString);
 if (await servicePlansForRemoval.SetSubscriptionStatusAsync(adminId, sessionId, empty, "active") != AccountStateResult.Conflict) throw new Exception("Reactivation allowed during removal.");
 if ((await removals.AdvanceAsync(TimeSpan.Zero)) != "completed") throw new Exception("Empty subscription removal did not complete.");
 await using (var done = conn.CreateCommand()) { done.CommandText = "SELECT status,removed_utc IS NOT NULL,removal_state IS NULL FROM hosting_subscriptions WHERE subscription_id=@id"; done.Parameters.AddWithValue("@id", empty.ToString("D")); await using var r = await done.ExecuteReaderAsync(); await r.ReadAsync(); if (r.GetString(0) != "cancelled" || !r.GetBoolean(1) || !r.GetBoolean(2)) throw new Exception("Completed removal state wrong."); }
 if ((await removals.RequestRemovalAsync(adminId, sessionId, [empty], TimeSpan.Zero))![0].Outcome != "notFound") throw new Exception("Removed subscription still requestable.");
 // Subscription with one website: IIS removal step, then blocked purge.
 await using (var site = conn.CreateCommand())
 {
  site.CommandText = "INSERT INTO hosting_websites (site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) SELECT @site,'removal-tenant',@sub,'server-a','rm-site',j.job_id,UTC_TIMESTAMP(6) FROM provisioning_jobs j WHERE j.job_id NOT IN (SELECT create_job_id FROM hosting_websites) LIMIT 1";
  site.Parameters.AddWithValue("@site", siteId.ToString("D")); site.Parameters.AddWithValue("@sub", withSite.ToString("D"));
  if (await site.ExecuteNonQueryAsync() == 1)
  {
   if ((await removals.RequestRemovalAsync(adminId, sessionId, [withSite], TimeSpan.Zero))![0].Outcome != "requested") throw new Exception("Site removal not requested.");
   if (await removals.AdvanceAsync(TimeSpan.Zero) != "operationQueued") throw new Exception("removeIis operation was not queued.");
   if (await removals.AdvanceAsync(TimeSpan.Zero) != "waiting") throw new Exception("Queued operation should be waited for.");
   await using var finish = conn.CreateCommand(); finish.CommandText = "UPDATE website_operations SET state='succeeded',finished_utc=UTC_TIMESTAMP(6) WHERE site_id=@site AND operation_kind='removeIis'"; finish.Parameters.AddWithValue("@site", siteId.ToString("D")); await finish.ExecuteNonQueryAsync();
   if (await removals.AdvanceAsync(TimeSpan.Zero) != "stepDone") throw new Exception("IIS step not completed.");
   if (await removals.AdvanceAsync(TimeSpan.Zero) != "waitingData") throw new Exception("Blocked purge step must stop the removal at waitingData.");
   Console.WriteLine("PASS paced subscription removal with IIS step and blocked data purge");
  }
  else Console.WriteLine("SKIP site removal steps (no unused job available)");
 }
 Console.WriteLine("PASS admin-only subscription removal request, duplicate/reactivation guards, completion and audit-ready state");
 await SubscriptionPurgeIntegration.RunAsync(connectionString, conn);
 await PleskImportIntegration.RunAsync(connectionString, conn);
 await BackupManagementIntegration.RunAsync(connectionString, conn);
 await SslOverviewIntegration.RunAsync(connectionString, conn);
 await SslUploadIntegration.RunAsync(connectionString, conn);
 await FtpAccountsIntegration.RunAsync(connectionString, conn);
 await ProtectedDirsIntegration.RunAsync(connectionString, conn);
 await DatabaseUsersIntegration.RunAsync(connectionString, conn);
 await ScheduledTasksIntegration.RunAsync(connectionString, conn);
 await PlanExpiryIntegration.RunAsync(connectionString, conn);
 await SubUserIntegration.RunAsync(connectionString, conn);
 await AddonIntegration.RunAsync(connectionString, conn);
 await SoleServerIntegration.RunAsync(conn);
 await ResellerRemovalIntegration.RunAsync(connectionString, conn);
await CustomerRemovalIntegration.RunAsync(connectionString, conn);
await NoticeIntegration.RunAsync(connectionString, conn);
}
return 0;

