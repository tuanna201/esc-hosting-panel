using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Scheduled-task manager against a disposable MariaDB: create/edit/delete, isolation, plan limit, run-now and refresh leases, Agent run reports, failure notices, history.</summary>
internal static class ScheduledTasksIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL scheduled tasks " + name); }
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
    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception { try { await action(); return false; } catch (T) { return true; } }

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var services = new MariaDbSiteServicesStore(connectionString);
        var leases = new MariaDbWebsiteOperationLeases(connectionString);
        var reports = new MariaDbScheduledTaskReports(connectionString);
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var tenant = "st-t-" + Guid.NewGuid().ToString("N")[..8]; var other = "st-o-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        await Exec(conn, "UPDATE website_operations SET state='needsAttention' WHERE state='queued'");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'St',UTC_TIMESTAMP(6)),(@o,'Other',UTC_TIMESTAMP(6));
INSERT IGNORE INTO tenant_servers(tenant_id,server_id) VALUES(@t,'server-a'),(@o,'server-a');
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@o);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));",
                ("@pin", pin), ("@t", tenant), ("@o", other), ("@a", D(admin)), ("@au", "st-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "st-cust-" + cust.ToString("N")[..8]),
                ("@as", D(adminSession)), ("@cs", D(custSession)));
            async Task<Guid> AddSite(string tenantId)
            {
                var site = Guid.NewGuid(); var job = Guid.NewGuid();
                await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,NULL,'st-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,NULL,'server-a',@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_hosting_settings(site_id,document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc) VALUES(@site,'httpdocs','php','8.3',0,0,UTC_TIMESTAMP(6));",
                    ("@job", D(job)), ("@tenant", tenantId), ("@key", "st-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", "s" + job.ToString("N")[..10]),
                    ("@host", "s" + job.ToString("N")[..10] + ".invalid"), ("@site", D(site)), ("@dom", D(Guid.NewGuid())));
                return site;
            }
            async Task<WebsiteOperationLease?> Claim() => await leases.TryClaimAuthenticatedAsync(agent);
            async Task<bool> Finish(WebsiteOperationLease l) => await leases.CompleteAuthenticatedAsync(agent, l.OperationId, l.LeaseToken, true);
            var site = await AddSite(tenant); var foreign = await AddSite(other);

            // --- Create with notification settings; extended schedules refused until the manager is on.
            Check(await Throws<ArgumentException>(() => services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "w", "httpGet", "/", "weekly", "1 03:00", true)), "weekly accepted while off");
            Check(await Throws<ArgumentException>(() => services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "n", "httpGet", "/", "daily", "03:00", true, default, true, null)), "notify without email");
            Check(await Throws<ArgumentException>(() => services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "n", "httpGet", "/", "daily", "03:00", true, default, true, "not mail")), "bad email");
            Check(await Throws<ArgumentException>(() => services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "n", "httpGet", "/", "interval", "4", true)), "4 minutes accepted");
            var created = await services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "Cron", "httpGet", "/cron.php", "weekly", "1 03:00", true, default, true, "ops@example.com", true);
            Check(created.Result == AccountStateResult.Success, "create weekly " + created.Result);
            var first = await Claim(); Check(first is { Kind: "syncTasks" } && first.ScheduledTasks.Count == 1 && first.ScheduledTasks[0].ScheduleKind == "weekly" && !first.ScheduledTasks[0].RunNow, "sync lease"); Check(await Finish(first!), "finish sync");
            Check((await services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "Cron", "httpGet", "/x", "daily", "03:00", true)).Result == AccountStateResult.Conflict, "duplicate name accepted");

            // --- Isolation: another tenant's customer cannot see, edit, delete, run or read history.
            Check(await services.ListScheduledTasksAsync(cust, custSession, tenant, site) is null, "foreign list");
            Check(await services.UpdateScheduledTaskAsync(cust, custSession, tenant, site, created.TaskId, "Hack", "httpGet", "/", "daily", "03:00", true, false, null, false) == AccountStateResult.Forbidden, "foreign update");
            Check(await services.DeleteScheduledTaskAsync(cust, custSession, tenant, site, created.TaskId) == AccountStateResult.Forbidden, "foreign delete");
            Check(await services.RequestTaskAgentWorkAsync(cust, custSession, tenant, site, created.TaskId) == AccountStateResult.Forbidden, "foreign run");
            Check(await services.ListScheduledTaskRunsAsync(cust, custSession, tenant, site, created.TaskId) is null, "foreign runs");
            Check(await services.UpdateScheduledTaskAsync(admin, adminSession, tenant, foreign, created.TaskId, "x", "httpGet", "/", "daily", "03:00", true, false, null, false) == AccountStateResult.NotFound, "task of another site");

            // --- Edit: values stored, a sync is queued, duplicate names refused, extended schedule refused when off.
            var second = await services.AddScheduledTaskAsync(admin, adminSession, tenant, site, "Second", "phpScript", "jobs/a.php", "interval", "15", false);
            Check(second.Result == AccountStateResult.Success, "second task"); var s2 = await Claim(); Check(s2 is not null && await Finish(s2), "second sync");
            Check(await services.UpdateScheduledTaskAsync(admin, adminSession, tenant, site, second.TaskId, "Cron", "httpGet", "/", "daily", "03:00", true, false, null, false) == AccountStateResult.Conflict, "rename to duplicate");
            Check(await Throws<ArgumentException>(() => services.UpdateScheduledTaskAsync(admin, adminSession, tenant, site, second.TaskId, "Second", "phpScript", "../x.php", "daily", "03:00", true, false, null, false)), "traversal in edit");
            Check(await Throws<ArgumentException>(() => services.UpdateScheduledTaskAsync(admin, adminSession, tenant, site, second.TaskId, "Second", "phpScript", "jobs/a.php", "monthly", "5 03:00", true, false, null, false)), "monthly when off");
            Check(await services.UpdateScheduledTaskAsync(admin, adminSession, tenant, site, second.TaskId, "Second edited", "phpScript", "jobs/b.php", "monthly", "5 03:00", true, true, "me@example.com", true) == AccountStateResult.Success, "edit");
            var edited = (await services.ListScheduledTasksAsync(admin, adminSession, tenant, site))!.Single(t => t.TaskId == second.TaskId);
            Check(edited is { Name: "Second edited", ActionValue: "jobs/b.php", ScheduleKind: "monthly", ScheduleValue: "5 03:00", Enabled: true, NotifyOnFailure: true, NotifyEmail: "me@example.com" }, "edit not stored");
            var s3 = await Claim(); Check(s3 is { Kind: "syncTasks" } && s3.ScheduledTasks.Count == 2, "edit queued a sync"); await Finish(s3!);
            Check(await services.ScheduledTaskSyncStateAsync(admin, adminSession, tenant, site) == "succeeded", "sync state");

            // --- Run now: marks the task, one Agent operation at a time, the lease says which task to run.
            Check(await services.RequestTaskAgentWorkAsync(admin, adminSession, tenant, site, Guid.NewGuid()) == AccountStateResult.NotFound, "run unknown task");
            Check(await services.RequestTaskAgentWorkAsync(admin, adminSession, tenant, site, created.TaskId) == AccountStateResult.Success, "run now");
            Check(await services.RequestTaskAgentWorkAsync(admin, adminSession, tenant, site, null) == AccountStateResult.Conflict, "second request while busy");
            var run = await Claim(); Check(run is { Kind: "runTask" } && run.ScheduledTasks.Single(t => t.TaskId == created.TaskId).RunNow && !run.ScheduledTasks.Single(t => t.TaskId == second.TaskId).RunNow, "run lease");

            // --- Agent reports: only for the leased operation, its server and its site's tasks.
            var ran = DateTime.UtcNow.AddSeconds(1);
            var foreignTask = (await services.AddScheduledTaskAsync(admin, adminSession, other, foreign, "F", "httpGet", "/", "daily", "03:00", true)).TaskId;
            var foreignSync = await Claim(); Check(foreignSync is { Kind: "syncTasks" }, "foreign sync lease"); await Finish(foreignSync!);
            Check(await reports.RecordAsync(agent, run!.OperationId, Guid.NewGuid(), [new(created.TaskId, ran, 22, false)]) is null, "wrong lease token accepted");
            Check(await reports.RecordAsync(new AgentIdentity("server-a", "windows", new string('0', 64)), run.OperationId, run.LeaseToken, [new(created.TaskId, ran, 22, false)]) is null, "wrong agent pin accepted");
            var notices = await reports.RecordAsync(agent, run.OperationId, run.LeaseToken, [new(created.TaskId, ran, 22, false), new(foreignTask, ran, 1, false), new(Guid.NewGuid(), ran, 1, false), new(second.TaskId, null, null, true)]);
            Check(notices is { Count: 1 } && notices[0] is { TaskName: "Cron", Email: "ops@example.com", ExitCode: 22 }, "failure notice");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_task_runs WHERE task_id=@i", ("@i", D(foreignTask))) == "0", "foreign task recorded");
            Check(await Scalar(conn, "SELECT last_status FROM website_scheduled_tasks WHERE task_id=@i", ("@i", D(second.TaskId))) == "running", "running state");
            Check(await Scalar(conn, "SELECT run_requested_utc IS NULL FROM website_scheduled_tasks WHERE task_id=@i", ("@i", D(created.TaskId))) == "1", "request not cleared");
            var runs = (await services.ListScheduledTaskRunsAsync(admin, adminSession, tenant, site, created.TaskId))!;
            Check(runs.Count == 1 && runs[0] is { Status: "failed", ExitCode: 22, Trigger: "manual" }, "history entry");
            // Same run reported again: no duplicate row and no second e-mail.
            var again = await reports.RecordAsync(agent, run.OperationId, run.LeaseToken, [new(created.TaskId, ran, 22, false)]);
            Check(again is { Count: 0 }, "duplicate notice"); Check((await services.ListScheduledTaskRunsAsync(admin, adminSession, tenant, site, created.TaskId))!.Count == 1, "duplicate history");
            Check(await Finish(run), "finish run");
            Check(await reports.RecordAsync(agent, run.OperationId, run.LeaseToken, [new(created.TaskId, ran.AddMinutes(5), 0, false)]) is null, "report after completion accepted");

            // --- Refresh: a later scheduled success is recorded as "schedule" and does not notify; the list shows it.
            Check(await services.RequestTaskAgentWorkAsync(admin, adminSession, tenant, site, null) == AccountStateResult.Success, "refresh");
            var poll = await Claim(); Check(poll is { Kind: "pollTasks" } && poll.ScheduledTasks.All(t => !t.RunNow), "poll lease");
            var ok = await reports.RecordAsync(agent, poll!.OperationId, poll.LeaseToken, [new(created.TaskId, ran.AddSeconds(30), 0, false)]);
            Check(ok is { Count: 0 }, "success notified"); await Finish(poll);
            var listed = (await services.ListScheduledTasksAsync(admin, adminSession, tenant, site))!.Single(t => t.TaskId == created.TaskId);
            Check(listed is { LastStatus: "success", LastExitCode: 0 } && listed.LastRunUtc is not null, "last run not shown");
            runs = (await services.ListScheduledTaskRunsAsync(admin, adminSession, tenant, site, created.TaskId))!;
            Check(runs.Count == 2 && runs[0].Trigger == "schedule" && runs[0].Status == "success", "history order");

            // --- Delete: the task and its history go, a sync is queued, the other site is untouched.
            Check(await services.DeleteScheduledTaskAsync(admin, adminSession, tenant, site, created.TaskId) == AccountStateResult.Success, "delete");
            Check(await services.DeleteScheduledTaskAsync(admin, adminSession, tenant, site, created.TaskId) == AccountStateResult.NotFound, "delete twice");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_task_runs WHERE task_id=@i", ("@i", D(created.TaskId))) == "0", "history left behind");
            var del = await Claim(); Check(del is { Kind: "syncTasks" } && del.ScheduledTasks.Count == 1, "delete sync"); await Finish(del!);
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_scheduled_tasks WHERE site_id=@s", ("@s", D(foreign))) == "1", "foreign task deleted");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name IN ('website.task.update','website.task.delete','website.task.run','website.task.refresh') AND target_id=@s", ("@s", D(site))) == "4", "audit");

            // --- Run now needs an enabled task.
            await services.UpdateScheduledTaskAsync(admin, adminSession, tenant, site, second.TaskId, "Second edited", "phpScript", "jobs/b.php", "monthly", "5 03:00", false, false, null, true);
            var off = await Claim(); if (off is not null) await Finish(off);
            Check(await services.RequestTaskAgentWorkAsync(admin, adminSession, tenant, site, second.TaskId) == AccountStateResult.Conflict, "run of a disabled task");
            Console.WriteLine("PASS scheduled tasks: edit, delete, run now, refresh, reports, notices, history, isolation");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@p WHERE server_id='server-a'", ("@p", previousPin));
        }
    }
}
