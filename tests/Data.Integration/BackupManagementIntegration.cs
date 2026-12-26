using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>
/// Backup management slice against a disposable MariaDB: delete = expire now, restore behind a pre-restore safety snapshot,
/// subscription-wide backup, admin overview and the global schedule. Tenant isolation is checked on every customer call.
/// No Agent, no filesystem, no real backups: the Agent's part is simulated through the same claim/complete store calls.
/// </summary>
internal static class BackupManagementIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL backup management: " + name); }

    private static async Task Exec(MySqlConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in parameters) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        await c.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Scalar(MySqlConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in parameters) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (await c.ExecuteScalarAsync())?.ToString();
    }
    private static string D(Guid id) => id.ToString("D");

    private static async Task<Guid> AddSite(MySqlConnection conn, Guid? subscription, string tenant, string label)
    {
        var site = Guid.NewGuid(); var job = Guid.NewGuid(); var name = label + site.ToString("N")[..8];
        await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,@sub,'bk-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,@sub,'server-a',@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_hosting_settings(site_id,document_root,runtime_kind,updated_utc) VALUES(@site,'.','static',UTC_TIMESTAMP(6));",
            ("@job", D(job)), ("@tenant", tenant), ("@sub", subscription is null ? null : D(subscription.Value)), ("@key", "bk-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", name),
            ("@host", name + ".bk.test"), ("@site", D(site)), ("@dom", D(Guid.NewGuid())));
        return site;
    }

    private static async Task<Guid> AddBackup(MySqlConnection conn, Guid site, string scope, bool withDb, string state = "ready", string origin = "manual", int days = 7)
    {
        var id = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,origin,state,created_utc,completed_utc,retention_until_utc,total_size_bytes,manifest_sha256)
VALUES(@b,@s,'bk-test',@scope,@origin,@state,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @days DAY),10,@m)",
            ("@b", D(id)), ("@s", D(site)), ("@scope", scope), ("@origin", origin), ("@state", state), ("@days", days), ("@m", new string('A', 64)));
        if (scope is "files" or "full")
            await Exec(conn, "INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,state,size_bytes,sha256,storage_key) VALUES(@i,@b,'files','succeeded',5,@h,@k)", ("@i", D(Guid.NewGuid())), ("@b", D(id)), ("@h", new string('B', 64)), ("@k", "s/" + id.ToString("N") + "/files.zip"));
        if (withDb)
        {
            var db = Guid.NewGuid();
            await Exec(conn, @"INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc) VALUES(@d,@s,'server-a','mariadb',@n,@l,100,'ready',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",
                ("@d", D(db)), ("@s", D(site)), ("@n", "bkdb" + db.ToString("N")[..10]), ("@l", "bkl" + db.ToString("N")[..10]));
            await Exec(conn, "INSERT INTO hosting_backup_items(item_id,backup_id,item_kind,database_id,engine,state,size_bytes,sha256,storage_key) VALUES(@i,@b,'database',@d,'mariadb','succeeded',5,@h,@k)", ("@i", D(Guid.NewGuid())), ("@b", D(id)), ("@d", D(db)), ("@h", new string('C', 64)), ("@k", "s/" + id.ToString("N") + "/db.bak"));
        }
        return id;
    }

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var backups = new MariaDbBackupStore(connectionString);
        var automation = new MariaDbBackupAutomationStore(connectionString);
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var tenant = "bk-tenant-" + Guid.NewGuid().ToString("N")[..8]; var other = "bk-other-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid(); var foreign = Guid.NewGuid(); var foreignSession = Guid.NewGuid();
        var plan = Guid.NewGuid(); var shortPlan = Guid.NewGuid(); var sub = Guid.NewGuid(); var shortSub = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        // Queued work left behind by earlier tests must not be claimed by the agent under test.
        await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE state IN('queued','leased')");
        await Exec(conn, "UPDATE website_backup_schedules SET enabled=0,next_run_utc=NULL");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6)),(@f,@fu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@fs,@f,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Backup tenant',UTC_TIMESTAMP(6)),(@o,'Other tenant',UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@t),(@f,@o);
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES(@p,@pc,'Backup plan',5,5,5,3,5,5,1000,1000,100,14,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),(@sp,@spc,'Short retention plan',5,5,5,3,5,5,1000,1000,100,3,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES(@sub,@t,@p,'Backup sub',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),(@ssub,@t,@sp,'Short sub',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
                ("@pin", pin), ("@a", D(admin)), ("@au", "bk-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "bk-cust-" + cust.ToString("N")[..8]), ("@f", D(foreign)), ("@fu", "bk-foreign-" + foreign.ToString("N")[..8]),
                ("@as", D(adminSession)), ("@cs", D(custSession)), ("@fs", D(foreignSession)), ("@t", tenant), ("@o", other), ("@p", D(plan)), ("@pc", "bp" + plan.ToString("N")[..10]), ("@sp", D(shortPlan)), ("@spc", "sp" + shortPlan.ToString("N")[..10]), ("@sub", D(sub)), ("@ssub", D(shortSub)));

            // ---------- Delete = expire now ----------
            var plain = await AddSite(conn, null, tenant, "bkp");
            var victim = await AddBackup(conn, plain, "files", false);
            Check(await backups.RequestDeleteAsync(foreign, foreignSession, other, plain, victim) == AccountStateResult.NotFound, "foreign tenant on own tenant id must not see site");
            Check(await backups.RequestDeleteAsync(foreign, foreignSession, tenant, plain, victim) == AccountStateResult.Forbidden, "foreign customer deleted another tenant's backup");
            Check(await Scalar(conn, "SELECT retention_until_utc>UTC_TIMESTAMP(6) FROM hosting_backup_sets WHERE backup_id=@b", ("@b", D(victim))) == "1", "backup expired by a refused call");
            var busy = await AddBackup(conn, plain, "files", false);
            await Exec(conn, "INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@o,@b,@s,'bk-test','export','queued',UTC_TIMESTAMP(6))", ("@o", D(Guid.NewGuid())), ("@b", D(busy)), ("@s", D(plain)));
            Check(await backups.RequestDeleteAsync(cust, custSession, tenant, plain, busy) == AccountStateResult.Conflict, "backup with a queued export was deleted");
            Check(await backups.RequestDeleteAsync(cust, custSession, tenant, plain, victim) == AccountStateResult.Success, "owner delete refused");
            Check(await Scalar(conn, "SELECT retention_until_utc<=UTC_TIMESTAMP(6) FROM hosting_backup_sets WHERE backup_id=@b", ("@b", D(victim))) == "1", "retention not expired by delete");
            Check(await backups.RequestDeleteAsync(cust, custSession, tenant, plain, victim) == AccountStateResult.Conflict, "second delete accepted");
            Check((await backups.RequestRestoreAsync(cust, custSession, tenant, plain, victim)).Result == AccountStateResult.NotFound, "deleted backup can still be restored");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='backup.delete.requested' AND target_id=@b", ("@b", D(victim))) == "1", "delete not audited");
            Check(await backups.RequestDeleteAsync(cust, custSession, tenant, plain, Guid.NewGuid()) == AccountStateResult.NotFound, "unknown backup");
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE backup_id=@b", ("@b", D(busy)));
            Console.WriteLine("PASS backup delete: owner only, refused while busy, restore blocked, audited");

            // ---------- Restore behind a safety snapshot ----------
            var source = await AddBackup(conn, plain, "full", true);
            var denied = await backups.RequestRestoreWithSafetyAsync(foreign, foreignSession, tenant, plain, source);
            Check(denied.Result == AccountStateResult.Forbidden, "foreign customer queued a restore");
            var restore = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, plain, source);
            Check(restore.Result == AccountStateResult.Success && restore.SafetyBackupId is not null, "safety restore refused");
            var safety = restore.SafetyBackupId!.Value;
            Check(await Scalar(conn, "SELECT CONCAT(scope_kind,'/',origin,'/',state,'/',DATEDIFF(retention_until_utc,UTC_TIMESTAMP(6))) FROM hosting_backup_sets WHERE backup_id=@b", ("@b", D(safety))) is "full/pre-restore/queued/6" or "full/pre-restore/queued/7", "safety snapshot scope/origin/retention");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM hosting_backup_items WHERE backup_id=@b", ("@b", D(safety))) == "2", "safety snapshot must cover files and the current database");
            Check(await Scalar(conn, "SELECT requires_backup_id FROM hosting_backup_operations WHERE operation_id=@o", ("@o", D(restore.OperationId))) == D(safety), "restore not tied to the snapshot");
            Check((await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, plain, source)).Result == AccountStateResult.Conflict, "second restore for the same backup accepted");
            Check(await backups.TryClaimRestoreAuthenticatedAsync(agent) is null, "restore claimable before the snapshot exists");
            // The Agent takes the snapshot first.
            var createLease = await backups.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: snapshot create not claimable");
            Check(createLease.BackupId == safety && createLease.Scope == "full", "agent claimed something other than the snapshot");
            Check(await backups.TryClaimRestoreAuthenticatedAsync(agent) is null, "restore claimable while the snapshot is still running");
            var results = createLease.Items.Select(i => new BackupItemResult(i.ItemId, i.Kind, i.DatabaseId, i.Engine, 1, new string('D', 64), "s/" + safety.ToString("N") + "/" + i.ItemId.ToString("N"), "succeeded", null)).ToList();
            Check(await backups.CompleteAuthenticatedAsync(agent, createLease.OperationId, createLease.LeaseToken, results, 2, new string('E', 64), true, null), "snapshot completion rejected");
            var restoreLease = await backups.TryClaimRestoreAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: restore not claimable after snapshot");
            Check(restoreLease.OperationId == restore.OperationId && restoreLease.BackupId == source, "wrong restore claimed");
            Check(await backups.CompleteRestoreAuthenticatedAsync(agent, restoreLease.OperationId, restoreLease.LeaseToken, true, null), "restore completion rejected");
            Check((await backups.ListAsync(cust, custSession, tenant, plain))!.Any(b => b.BackupId == safety && b.Origin == "pre-restore" && b.State == "ready"), "snapshot missing from the customer's list");
            Console.WriteLine("PASS restore waits for a ready pre-restore snapshot and then runs");

            // Snapshot fails: the restore is cancelled and never reaches the Agent.
            var source2 = await AddBackup(conn, plain, "files", false);
            var second = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, plain, source2);
            Check(second.Result == AccountStateResult.Success, "second safety restore refused");
            var lease2 = await backups.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: second snapshot not claimable");
            var failed = lease2.Items.Select(i => new BackupItemResult(i.ItemId, i.Kind, i.DatabaseId, i.Engine, 0, new string('0', 64), "failed/" + i.ItemId.ToString("N"), "failed", "backup-item-failed")).ToList();
            Check(await backups.CompleteAuthenticatedAsync(agent, lease2.OperationId, lease2.LeaseToken, failed, 0, new string('0', 64), false, "backup-item-failed"), "failed snapshot completion rejected");
            Check(await Scalar(conn, "SELECT CONCAT(state,'/',error_code) FROM hosting_backup_operations WHERE operation_id=@o", ("@o", D(second.OperationId))) == "cancelled/safety-snapshot-failed", "restore not cancelled after failed snapshot");
            Check(await backups.TryClaimRestoreAuthenticatedAsync(agent) is null, "cancelled restore was claimable");
            Console.WriteLine("PASS failed snapshot cancels the restore; live site untouched");

            // Stalled restore: snapshot never ran, six hours pass.
            await Exec(conn, "UPDATE hosting_backup_sets SET state='needsAttention' WHERE backup_id=@b", ("@b", D(second.SafetyBackupId!.Value)));
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE backup_id=@b", ("@b", D(second.SafetyBackupId!.Value)));
            var source3 = await AddBackup(conn, plain, "files", false);
            var third = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, plain, source3);
            Check(third.Result == AccountStateResult.Success, "third safety restore refused");
            await Exec(conn, "UPDATE hosting_backup_operations SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 7 HOUR) WHERE operation_id=@o", ("@o", D(third.OperationId)));
            Check(await backups.TryClaimRestoreAuthenticatedAsync(agent) is null, "stalled restore claimed");
            Check(await Scalar(conn, "SELECT CONCAT(state,'/',error_code) FROM hosting_backup_operations WHERE operation_id=@o", ("@o", D(third.OperationId))) == "cancelled/safety-snapshot-unavailable", "stalled restore not cancelled");
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE state IN('queued','leased')");
            Console.WriteLine("PASS stalled restore is cancelled after six hours");

            // Quota awareness: the plan keeps backups only 3 days, so a 7-day snapshot is refused and nothing is queued.
            var limited = await AddSite(conn, shortSub, tenant, "bkq");
            var limitedSource = await AddBackup(conn, limited, "files", false);
            Check((await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, limited, limitedSource)).Result == AccountStateResult.Conflict, "snapshot ignored the plan's retention limit");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM hosting_backup_operations WHERE site_id=@s AND state='queued'", ("@s", D(limited))) == "0", "operations queued for a refused restore");

            // Snapshots pile up? Only the newest SafetySnapshotsKeptPerSite stay unexpired.
            var prune = await AddSite(conn, null, tenant, "bkr");
            for (var i = 0; i < 4; i++)
            {
                var src = await AddBackup(conn, prune, "files", false);
                var r = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, prune, src);
                Check(r.Result == AccountStateResult.Success, "prune round " + i);
                var l = await backups.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: prune snapshot not claimable");
                Check(await backups.CompleteAuthenticatedAsync(agent, l.OperationId, l.LeaseToken, l.Items.Select(x => new BackupItemResult(x.ItemId, x.Kind, null, null, 1, new string('D', 64), "s/" + l.BackupId.ToString("N") + "/f", "succeeded", null)).ToList(), 1, new string('E', 64), true, null), "prune completion");
                var rl = await backups.TryClaimRestoreAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: prune restore not claimable");
                Check(await backups.CompleteRestoreAuthenticatedAsync(agent, rl.OperationId, rl.LeaseToken, true, null), "prune restore completion");
            }
            Check(await Scalar(conn, "SELECT COUNT(*) FROM hosting_backup_sets WHERE site_id=@s AND origin='pre-restore' AND retention_until_utc>UTC_TIMESTAMP(6)", ("@s", D(prune))) == MariaDbBackupStore.SafetySnapshotsKeptPerSite.ToString(), "old safety snapshots not expired");
            Console.WriteLine("PASS safety snapshot is quota-aware and bounded per site");

            // ---------- Backup every website of a subscription ----------
            var subSiteA = await AddSite(conn, sub, tenant, "bsa"); var subSiteB = await AddSite(conn, sub, tenant, "bsb");
            await Exec(conn, "INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) SELECT @o,@b,@s,'bk-test','create','queued',UTC_TIMESTAMP(6) FROM DUAL", ("@o", D(Guid.NewGuid())), ("@b", D(await AddBackup(conn, subSiteB, "files", false, "queued"))), ("@s", D(subSiteB)));
            Check(await backups.RequestSubscriptionBackupAsync(foreign, foreignSession, tenant, sub, "files", 7) is null, "foreign customer backed up another tenant's subscription");
            var outcomes = await backups.RequestSubscriptionBackupAsync(cust, custSession, tenant, sub, "files", 7) ?? throw new Exception("FAIL backup management: owner refused");
            Check(outcomes.Count == 2 && outcomes.Single(o => o.SiteId == subSiteA).Status == "queued" && outcomes.Single(o => o.SiteId == subSiteB).Status == "conflict", "per-website outcome (one busy website must not block the other)");
            Check(outcomes.All(o => o.SiteId != plain && o.SiteId != limited), "websites of other subscriptions included");
            Check((await backups.RequestSubscriptionBackupAsync(admin, adminSession, other, sub, "files", 7))!.Count == 0, "subscription of another tenant id leaked websites");
            bool badScope = false; try { await backups.RequestSubscriptionBackupAsync(cust, custSession, tenant, sub, "everything", 7); } catch (ArgumentException) { badScope = true; }
            Check(badScope, "invalid scope accepted");
            Console.WriteLine("PASS subscription backup: tenant isolation, per-website outcomes, plan retention");

            // ---------- Admin overview ----------
            Check(await automation.GetOverviewAsync(cust, custSession, null, null, 10) is null, "customer read the admin overview");
            var overview = await automation.GetOverviewAsync(admin, adminSession, tenant, null, 500) ?? throw new Exception("FAIL backup management: admin overview refused");
            Check(overview.Websites > 0 && overview.ByState.Any(s => s.State == "ready" && s.Count > 0) && overview.Recent.Count > 0 && overview.Recent.Count <= 200 && overview.Recent.All(r => r.TenantId == tenant), "overview content or tenant filter");
            Check((await automation.GetOverviewAsync(admin, adminSession, null, "ready", 3))!.Recent.All(r => r.State == "ready"), "state filter");
            bool badState = false; try { await automation.GetOverviewAsync(admin, adminSession, null, "x'; DROP TABLE y;--", 3); } catch (ArgumentException) { badState = true; }
            Check(badState, "free-form state accepted");
            Console.WriteLine("PASS admin overview is admin-only, filtered and bounded");

            // ---------- Global schedule ----------
            await Exec(conn, "DELETE FROM website_backup_schedules WHERE inherited=1");
            var own = await AddSite(conn, null, tenant, "bgo"); var inherit = await AddSite(conn, null, tenant, "bgi");
            Check(await automation.SetScheduleAsync(cust, custSession, tenant, own, "files", "daily", null, "04:30", 5, true) == AccountStateResult.Success, "own schedule not saved");
            Check(await automation.SetGlobalScheduleAsync(cust, custSession, "full", "daily", null, "02:00", 7, true) == AccountStateResult.Forbidden, "customer set the global schedule");
            bool badCadence = false; try { await automation.SetGlobalScheduleAsync(admin, adminSession, "full", "hourly", null, "02:00", 7, true); } catch (ArgumentException) { badCadence = true; }
            Check(badCadence, "invalid cadence accepted");
            Check(await automation.SetGlobalScheduleAsync(admin, adminSession, "full", "weekly", 3, "02:00", 9, true) == AccountStateResult.Success, "global schedule not saved");
            Check(await Scalar(conn, "SELECT CONCAT(scope_kind,'/',time_utc,'/',retention_days,'/',inherited) FROM website_backup_schedules WHERE site_id=@s", ("@s", D(own))) == "files/04:30:00/5/0", "global schedule overwrote a website's own schedule");
            var inheritedRow = await Scalar(conn, "SELECT CONCAT(scope_kind,'/',cadence_kind,'/',day_of_week,'/',retention_days,'/',enabled,'/',inherited,'/',time_utc>='02:00:00' AND time_utc<'03:00:00',IF(next_run_utc>UTC_TIMESTAMP(6),'/future','/past')) FROM website_backup_schedules WHERE site_id=@s", ("@s", D(inherit)));
            Check(inheritedRow == "full/weekly/3/9/1/1/1/future", "inherited schedule row: " + inheritedRow);
            var late = Convert.ToInt32(await Scalar(conn, "SELECT COUNT(*) FROM website_backup_schedules WHERE inherited=1 AND (time_utc<'02:00:00' OR time_utc>='03:00:00')"));
            Check(late == 0, "stagger left the one-hour window");
            Check(await Scalar(conn, "SELECT COUNT(DISTINCT time_utc)>1 FROM website_backup_schedules WHERE inherited=1") == "1", "no stagger across websites");
            // A website that appears later is picked up when its Agent polls.
            var newcomer = await AddSite(conn, null, tenant, "bgn");
            await automation.EnqueueDueSchedulesAuthenticatedAsync(agent);
            Check(await Scalar(conn, "SELECT inherited+0 FROM website_backup_schedules WHERE site_id=@s", ("@s", D(newcomer))) == "1", "new website did not inherit the default");
            // A customer who edits their schedule leaves the default for good, even after the default changes.
            Check(await automation.SetScheduleAsync(cust, custSession, tenant, inherit, "databases", "daily", null, "05:00", 3, false) == AccountStateResult.Success, "customer schedule edit");
            Check(await automation.SetGlobalScheduleAsync(admin, adminSession, "files", "daily", null, "01:00", 5, true) == AccountStateResult.Success, "global schedule update");
            Check(await Scalar(conn, "SELECT CONCAT(scope_kind,'/',enabled,'/',inherited) FROM website_backup_schedules WHERE site_id=@s", ("@s", D(inherit))) == "databases/0/0", "customer opt-out overwritten");
            Check(await Scalar(conn, "SELECT scope_kind FROM website_backup_schedules WHERE site_id=@s", ("@s", D(newcomer))) == "files", "inheriting website not re-pointed");
            Check((await automation.GetGlobalScheduleAsync(admin, adminSession))!.InheritedWebsites > 0, "inherited count");
            Check(await automation.GetGlobalScheduleAsync(cust, custSession) is null, "customer read the global schedule");
            // Due schedules produce 'scheduled' sets whose retention never exceeds the plan.
            var planned = await AddSite(conn, shortSub, tenant, "bgp");
            await Exec(conn, "UPDATE website_backup_schedules SET next_run_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE site_id=@s", ("@s", D(newcomer)));
            await Exec(conn, "INSERT INTO website_backup_schedules(site_id,updated_by,scope_kind,cadence_kind,day_of_week,time_utc,retention_days,enabled,inherited,next_run_utc,updated_utc) VALUES(@s,@a,'files','daily',NULL,'03:00:00',30,1,0,DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE),UTC_TIMESTAMP(6))", ("@s", D(planned)), ("@a", D(admin)));
            Check(await automation.EnqueueDueSchedulesAuthenticatedAsync(agent) >= 1, "due schedule not enqueued");
            Check(await Scalar(conn, "SELECT CONCAT(origin,'/',DATEDIFF(retention_until_utc,UTC_TIMESTAMP(6))) FROM hosting_backup_sets WHERE site_id=@s ORDER BY created_utc DESC LIMIT 1", ("@s", D(planned))) is "scheduled/2" or "scheduled/3", "scheduled backup origin or plan retention clamp");
            // Turning the default off removes only inherited rows.
            Check(await automation.SetGlobalScheduleAsync(admin, adminSession, "full", "daily", null, "02:00", 7, false) == AccountStateResult.Success, "disable global");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_backup_schedules WHERE inherited=1") == "0" && await Scalar(conn, "SELECT COUNT(*) FROM website_backup_schedules WHERE site_id IN(@a,@b)", ("@a", D(own)), ("@b", D(inherit))) == "2", "disabling the default removed customer schedules");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='backup.global-schedule.update' AND actor_id=@a", ("@a", D(admin))) == "3", "global schedule changes not audited");
            Console.WriteLine("PASS global schedule: inherit/override/opt-out, stagger, plan clamp, audit");

            // ---------- Plesk-style Backup Manager (migration 068) ----------
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE state IN('queued','leased','needsAttention')");
            var pm = await AddSite(conn, null, tenant, "pmx");
            var pmOther = await AddSite(conn, null, other, "pmo");
            var full = await AddBackup(conn, pm, "full", true, "ready", "scheduled");
            var filesOnly = await AddBackup(conn, pm, "files", false);
            var foreignBackup = await AddBackup(conn, pmOther, "files", false);

            // One list for the tenant, tenant-isolated, with component flags.
            var tenantList = await backups.ListTenantAsync(cust, custSession, tenant, null, 100);
            Check(tenantList is not null && tenantList.Any(r => r.BackupId == full && r.HasFiles && r.HasDatabases && r.Origin == "scheduled" && r.Hostname.EndsWith(".bk.test")), "tenant list misses a backup or its components");
            Check(tenantList!.Any(r => r.BackupId == filesOnly && r.HasFiles && !r.HasDatabases), "files-only backup shows a database");
            Check(!tenantList!.Any(r => r.BackupId == foreignBackup), "tenant list leaked another tenant's backup");
            Check(await backups.ListTenantAsync(foreign, foreignSession, tenant, null, 100) is null, "foreign customer listed another tenant's backups");
            Check((await backups.ListTenantAsync(cust, custSession, tenant, pm, 100))!.All(r => r.SiteId == pm), "site filter ignored");
            Check((await backups.ListTenantAsync(cust, custSession, tenant, pmOther, 100))!.Count == 0, "site of another tenant listed through own tenant id");
            Check((await backups.ListTenantAsync(admin, adminSession, tenant, null, 100)) is { Count: > 0 }, "admin cannot list a tenant");
            Check((await backups.ListTenantAsync(cust, custSession, tenant, null, 1))!.Count == 1, "limit ignored");
            Console.WriteLine("PASS tenant-wide backup list: isolation, component flags, filter, limit");

            // Partial restore: only the chosen component reaches the Agent, and the snapshot covers only that component.
            var partial = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, pm, full, default, "databases");
            Check(partial.Result == AccountStateResult.Success && partial.SafetyBackupId is not null, "databases-only restore refused");
            Check(await Scalar(conn, "SELECT scope_kind FROM hosting_backup_sets WHERE backup_id=@b", ("@b", D(partial.SafetyBackupId!.Value))) == "databases", "snapshot must cover only the restored component");
            Check(await Scalar(conn, "SELECT restore_components FROM hosting_backup_operations WHERE operation_id=@o", ("@o", D(partial.OperationId))) == "databases", "component not stored on the restore");
            var snapLease = await backups.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: partial snapshot not claimable");
            var snapResults = snapLease.Items.Select(i => new BackupItemResult(i.ItemId, i.Kind, i.DatabaseId, i.Engine, 1, new string('D', 64), "s/" + snapLease.BackupId.ToString("N") + "/" + i.ItemId.ToString("N"), "succeeded", null)).ToList();
            Check(await backups.CompleteAuthenticatedAsync(agent, snapLease.OperationId, snapLease.LeaseToken, snapResults, 2, new string('E', 64), true, null), "partial snapshot completion rejected");
            var partialLease = await backups.TryClaimRestoreAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: partial restore not claimable");
            Check(partialLease.BackupId == full && partialLease.Items.Count > 0 && partialLease.Items.All(i => i.Kind == "database"), "databases-only restore leased files");
            Check(await backups.CompleteRestoreAuthenticatedAsync(agent, partialLease.OperationId, partialLease.LeaseToken, true, null), "partial restore completion rejected");

            var filesRestore = await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, pm, full, default, "files");
            Check(filesRestore.Result == AccountStateResult.Success, "files-only restore refused");
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE state IN('queued','leased')");
            Check((await backups.RequestRestoreWithSafetyAsync(cust, custSession, tenant, pm, filesOnly, default, "databases")).Result == AccountStateResult.Conflict, "databases restore of a files-only backup accepted");
            Check((await backups.RequestRestoreAsync(cust, custSession, tenant, pm, filesOnly, default, "databases")).Result == AccountStateResult.Conflict, "plain databases restore of a files-only backup accepted");
            Check((await backups.RequestRestoreWithSafetyAsync(foreign, foreignSession, tenant, pm, full, default, "files")).Result == AccountStateResult.Forbidden, "foreign customer queued a partial restore");
            var rejected = false; try { await backups.RequestRestoreAsync(cust, custSession, tenant, pm, full, default, "mail"); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "unknown restore component accepted");
            var plainPartial = await backups.RequestRestoreAsync(cust, custSession, tenant, pm, full, default, "files");
            Check(plainPartial.Result == AccountStateResult.Success, "plain files-only restore refused");
            var plainLease = await backups.TryClaimRestoreAuthenticatedAsync(agent) ?? throw new Exception("FAIL backup management: plain partial restore not claimable");
            Check(plainLease.Items.Count > 0 && plainLease.Items.All(i => i.Kind == "files"), "files-only restore leased databases");
            Check(await backups.CompleteRestoreAuthenticatedAsync(agent, plainLease.OperationId, plainLease.LeaseToken, true, null), "plain partial restore completion rejected");
            Console.WriteLine("PASS partial restore: only the chosen component is leased and snapshotted; wrong component, foreign tenant and unknown value refused");

            // Keep-count: the newest N scheduled backups stay; manual and busy ones are never expired.
            var kc = await AddSite(conn, null, tenant, "kcp");
            var keepIds = new List<Guid>();
            for (var n = 0; n < 4; n++)
            {
                var id = await AddBackup(conn, kc, "files", false, "ready", "scheduled");
                await Exec(conn, "UPDATE hosting_backup_sets SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL @m MINUTE) WHERE backup_id=@b", ("@m", 40 - n * 10), ("@b", D(id)));
                keepIds.Add(id);
            }
            var manualKeep = await AddBackup(conn, kc, "files", false, "ready", "manual");
            await Exec(conn, "UPDATE hosting_backup_sets SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 90 MINUTE) WHERE backup_id=@b", ("@b", D(manualKeep)));
            await Exec(conn, "INSERT INTO hosting_backup_operations(operation_id,backup_id,site_id,actor_id,operation_kind,state,created_utc) VALUES(@o,@b,@s,'bk-test','export','queued',UTC_TIMESTAMP(6))", ("@o", D(Guid.NewGuid())), ("@b", D(keepIds[0])), ("@s", D(kc)));
            await using (var keepTx = await conn.BeginTransactionAsync())
            {
                await MariaDbBackupAutomationStore.ExpireOldScheduledAsync(conn, keepTx, kc, 2, default);
                await keepTx.CommitAsync();
            }
            // keepIds[3] is newest. keep=2 means the new backup being queued plus one existing: keepIds[3] stays; keepIds[1],[2] expire; keepIds[0] is busy and stays.
            string Expired(Guid id) => "SELECT retention_until_utc<=UTC_TIMESTAMP(6) FROM hosting_backup_sets WHERE backup_id='" + D(id) + "'";
            Check(await Scalar(conn, Expired(keepIds[3])) == "0", "newest scheduled backup expired");
            Check(await Scalar(conn, Expired(keepIds[2])) == "1" && await Scalar(conn, Expired(keepIds[1])) == "1", "surplus scheduled backups not expired");
            Check(await Scalar(conn, Expired(keepIds[0])) == "0", "busy scheduled backup expired");
            Check(await Scalar(conn, Expired(manualKeep)) == "0", "manual backup expired by keep-count");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='backup.keep-count.expired' AND target_id=@b", ("@b", D(keepIds[1]))) == "1", "keep-count expiry not audited");
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE backup_id=@b", ("@b", D(keepIds[0])));

            // Keep-count is stored with the schedule, validated, and survives a read.
            Check(await automation.SetScheduleAsync(cust, custSession, tenant, kc, "full", "daily", null, "03:00", 7, true, default, 5) == AccountStateResult.Success, "schedule with keep-count refused");
            Check((await automation.GetScheduleAsync(cust, custSession, tenant, kc))!.KeepCount == 5, "keep-count not stored");
            Check(await automation.SetScheduleAsync(cust, custSession, tenant, kc, "full", "daily", null, "03:00", 7, true) == AccountStateResult.Success && (await automation.GetScheduleAsync(cust, custSession, tenant, kc))!.KeepCount is null, "keep-count not cleared by a plain save");
            foreach (var bad in new[] { 0, 61, -3 })
            {
                var threw = false; try { await automation.SetScheduleAsync(cust, custSession, tenant, kc, "full", "daily", null, "03:00", 7, true, default, bad); } catch (ArgumentException) { threw = true; }
                Check(threw, "invalid keep-count " + bad + " accepted");
            }
            Check(await automation.SetScheduleAsync(foreign, foreignSession, tenant, kc, "full", "daily", null, "03:00", 7, true, default, 3) == AccountStateResult.Forbidden, "foreign customer set a schedule");
            Console.WriteLine("PASS keep-count: newest N kept, manual and busy never touched, validated, audited, tenant-isolated");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a'", ("@pin", previousPin));
            await Exec(conn, "UPDATE hosting_backup_operations SET state='expired' WHERE state IN('queued','leased')");
            await Exec(conn, "UPDATE website_backup_schedules SET enabled=0,next_run_utc=NULL");
        }
    }
}
