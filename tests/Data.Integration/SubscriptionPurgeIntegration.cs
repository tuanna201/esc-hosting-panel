using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Subscription data deletion against a disposable MariaDB: gate, ordering, lease scope, tenant isolation, consistency check.</summary>
internal static class SubscriptionPurgeIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }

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

    private sealed record Site(Guid Id, Guid Db, Guid Access, Guid Backup, Guid Order, string Cert, string Host);

    private static async Task<Site> AddSite(MySqlConnection conn, Guid subscription, string tenant, string label, bool withResources = true)
    {
        var s = new Site(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray()), label + "-" + Guid.NewGuid().ToString("N")[..8] + ".example.test");
        var job = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,@sub,'purge-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,@sub,'server-a',@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));",
            ("@job", D(job)), ("@tenant", tenant), ("@sub", D(subscription)), ("@key", "purge-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", label + job.ToString("N")[..8]), ("@host", s.Host), ("@site", D(s.Id)), ("@dom", D(Guid.NewGuid())));
        if (withResources)
        {
            await Exec(conn, @"INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc) VALUES(@db,@site,'server-a','mariadb',@dn,@ln,100,'ready',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO website_transfer_access(access_id,site_id,protocol,login_name,enabled,created_utc,updated_utc) VALUES(@acc,@site,'ftp',@login,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO hosting_backup_sets(backup_id,site_id,requested_by,scope_kind,state,created_utc,retention_until_utc) VALUES(@bk,@site,'purge-test','full','ready',UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 7 DAY));
INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,created_utc,updated_utc,certificate_sha256) VALUES(@ord,@site,@host,'acme-http01','issued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@cert);",
                ("@db", D(s.Db)), ("@site", D(s.Id)), ("@dn", SubscriptionPurgeNames.DatabaseName(s.Db)), ("@ln", SubscriptionPurgeNames.DatabaseLogin(s.Db)), ("@acc", D(s.Access)), ("@login", "ftp" + s.Access.ToString("N")[..10]),
                ("@bk", D(s.Backup)), ("@ord", D(s.Order)), ("@host", s.Host), ("@cert", s.Cert));
        }
        return s;
    }

    /// <summary>What the real removeIis completion does to the catalog, without needing an Agent.</summary>
    private static async Task FinishIis(MySqlConnection conn, Guid site)
    {
        await Exec(conn, "UPDATE website_operations SET state='succeeded',finished_utc=UTC_TIMESTAMP(6) WHERE site_id=@s AND operation_kind='removeIis'; UPDATE hosting_websites SET deprovisioned_utc=UTC_TIMESTAMP(6) WHERE site_id=@s; INSERT IGNORE INTO website_retention(site_id,state,retain_until_utc,updated_utc) VALUES(@s,'retained',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 DAY),UTC_TIMESTAMP(6));", ("@s", D(site)));
    }

    private static IReadOnlyList<PurgeItemReport> GoodReport(Site s, bool includeDb = true) => new List<PurgeItemReport>
    {
        new("transfer", D(s.Access), "deleted"), new("certificate", D(s.Order), "deleted"),
        includeDb ? new("database", D(s.Db), "deleted") : new("database", D(Guid.NewGuid()), "absent"),
        new("backup", D(s.Backup), "deleted"), new("files", D(s.Id), "deleted"), new("consistency", "siblings", "absent")
    };

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var on = new MariaDbSubscriptionRemovalStore(connectionString, dataDeletionEnabled: true);
        var off = new MariaDbSubscriptionRemovalStore(connectionString);
        var purge = new MariaDbSubscriptionPurgeStore(connectionString);
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var wrongServer = new AgentIdentity("server-b", "windows", new string('B', 64));
        var tenant = "purge-tenant-" + Guid.NewGuid().ToString("N")[..8]; var other = "purge-other-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var session = Guid.NewGuid(); var plan = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        // Removals left over from earlier tests in this disposable database must not be picked up by the worker under test.
        await Exec(conn, "UPDATE subscription_removals SET state='needsAttention' WHERE state IN('queued','running','waitingData')");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@u,'x','Admin',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@s,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Purge',UTC_TIMESTAMP(6)),(@o,'Other',UTC_TIMESTAMP(6));
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES(@p,@pc,'Purge plan',5,5,5,5,5,5,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
                ("@pin", pin), ("@a", D(admin)), ("@u", "purge-admin-" + admin.ToString("N")[..8]), ("@s", D(session)), ("@t", tenant), ("@o", other), ("@p", D(plan)), ("@pc", "pg" + plan.ToString("N")[..10]));
            var s1 = Guid.NewGuid(); var s2 = Guid.NewGuid(); var s3 = Guid.NewGuid();
            foreach (var (id, t, n) in new[] { (s1, tenant, "purge-1"), (s2, other, "purge-other"), (s3, tenant, "purge-3") })
                await Exec(conn, "INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES(@i,@t,@p,@n,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))", ("@i", D(id)), ("@t", t), ("@p", D(plan)), ("@n", n));
            var a = await AddSite(conn, s1, tenant, "pa"); var b = await AddSite(conn, s1, tenant, "pb");
            var c = await AddSite(conn, s2, other, "pc"); // another tenant's subscription: must never be touched

            // --- Gate: with data deletion off nothing is ever queued, and the Agent has nothing to claim.
            Check((await off.RequestRemovalAsync(admin, session, [s1], TimeSpan.Zero))![0].Outcome == "requested", "purge removal not requested");
            var first = new[] { a, b }.OrderBy(x => x.Id.ToString("D"), StringComparer.Ordinal).ToArray();
            // Steps are ordered by site id: first[0] removeIis, first[0] purge, first[1] removeIis, first[1] purge.
            Check(await off.AdvanceAsync(TimeSpan.Zero) == "operationQueued", "removeIis not queued");
            await FinishIis(conn, first[0].Id);
            Check(await off.AdvanceAsync(TimeSpan.Zero) == "stepDone", "removeIis not done");
            Check(await off.AdvanceAsync(TimeSpan.Zero) == "operationQueued", "second removeIis not queued (a blocked purge must not stop later IIS steps)");
            await FinishIis(conn, first[1].Id);
            Check(await off.AdvanceAsync(TimeSpan.Zero) == "stepDone", "second removeIis not done");
            Check(await off.AdvanceAsync(TimeSpan.Zero) == "waitingData", "gate off must stop at waitingData");
            Check(await purge.TryClaimAuthenticatedAsync(agent) is null, "lease exists while data deletion is off");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM subscription_purge_operations WHERE subscription_id=@s", ("@s", D(s1))) == "0", "purge operation created while off");

            // --- Gate on: the parked removal resumes. The purge for site 1 is queued only after its removeIis step.
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "purgeQueued", "purge not queued after enabling");
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "waiting", "queued purge must be waited for");
            Check(await purge.TryClaimAuthenticatedAsync(wrongServer) is null, "foreign server claimed a purge lease");
            var lease = await purge.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL no purge lease");
            Check(lease.SiteId == first[0].Id && lease.SubscriptionId == s1 && lease.Databases.Count == 1 && lease.Databases[0].DatabaseId == first[0].Db
                && lease.Databases[0].DatabaseName == SubscriptionPurgeNames.DatabaseName(first[0].Db) && lease.Transfer.Count == 1 && lease.Backups.Count == 1 && lease.Backups[0].OwnsArtifacts
                && lease.Certificates.Count == 1 && !lease.Certificates[0].SharedElsewhere && lease.Hostnames.SequenceEqual([first[0].Host]) && !lease.LastSiteOfSubscription, "lease content or scope wrong");
            Check(await purge.TryClaimAuthenticatedAsync(agent) is null, "second claim while one is leased");
            Check(!await purge.CompleteAuthenticatedAsync(agent, lease.OperationId, Guid.NewGuid(), true, GoodReport(first[0])), "wrong lease token accepted");
            Check(!await purge.CompleteAuthenticatedAsync(wrongServer, lease.OperationId, lease.LeaseToken, true, GoodReport(first[0])), "foreign server completed lease");

            // Agent claims success but the database row is still recorded: the panel's own check refuses to call it done.
            Check(await purge.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, GoodReport(first[0], includeDb: false)), "complete rejected");
            Check(await Scalar(conn, "SELECT state FROM subscription_purge_operations WHERE operation_id=@o", ("@o", D(lease.OperationId))) == "needsAttention", "inconsistent report accepted as success");
            Check(await Scalar(conn, "SELECT error_code FROM subscription_purge_operations WHERE operation_id=@o", ("@o", D(lease.OperationId))) == "consistency_remaining", "consistency error code");
            Check(await Scalar(conn, "SELECT state FROM website_databases WHERE database_id=@d", ("@d", D(first[0].Db))) == "ready", "database marked deleted without agent proof");
            Check(await Scalar(conn, "SELECT state FROM website_retention WHERE site_id=@s", ("@s", D(first[0].Id))) == "retained", "retention purged on failure");
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "retryScheduled", "failed purge not retried");
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "purgeQueued", "retry not queued");
            lease = await purge.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL no retry lease");

            // A hostile/buggy report also lists another tenant's resources: they must not be marked deleted.
            var report = GoodReport(first[0]).Concat([new PurgeItemReport("database", D(c.Db), "deleted"), new("backup", D(c.Backup), "deleted"), new("transfer", D(c.Access), "deleted"), new("certificate", D(c.Order), "deleted")]).ToArray();
            Check(await purge.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, report), "good report rejected");
            Check(await Scalar(conn, "SELECT state FROM subscription_purge_operations WHERE operation_id=@o", ("@o", D(lease.OperationId))) == "succeeded", "good report not succeeded");
            Check(await Scalar(conn, "SELECT state FROM website_databases WHERE database_id=@d", ("@d", D(first[0].Db))) == "deleted"
                && await Scalar(conn, "SELECT COUNT(*) FROM website_transfer_access WHERE access_id=@d", ("@d", D(first[0].Access))) == "0"
                && await Scalar(conn, "SELECT state FROM hosting_backup_sets WHERE backup_id=@d", ("@d", D(first[0].Backup))) == "deleted"
                && await Scalar(conn, "SELECT state FROM website_ssl_orders WHERE order_id=@d", ("@d", D(first[0].Order))) == "deleted"
                && await Scalar(conn, "SELECT state FROM website_retention WHERE site_id=@s", ("@s", D(first[0].Id))) == "purged", "site resources not marked deleted");
            Check(await Scalar(conn, "SELECT state FROM website_databases WHERE database_id=@d", ("@d", D(c.Db))) == "ready"
                && await Scalar(conn, "SELECT COUNT(*) FROM website_transfer_access WHERE access_id=@d", ("@d", D(c.Access))) == "1"
                && await Scalar(conn, "SELECT state FROM hosting_backup_sets WHERE backup_id=@d", ("@d", D(c.Backup))) == "ready"
                && await Scalar(conn, "SELECT state FROM website_ssl_orders WHERE order_id=@d", ("@d", D(c.Order))) == "issued", "another tenant's resources were touched");
            Check(await purge.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, report) == false, "lease reusable after completion");
            Check(await on.AdvanceAsync(TimeSpan.FromHours(1)) == "stepDone", "purge step not done");

            // --- Pacing: the next website's purge waits for the step delay and never runs early.
            Check(await on.AdvanceAsync(TimeSpan.FromHours(1)) is null, "next step ran before the step delay");
            await Exec(conn, "UPDATE subscription_removal_steps SET not_before_utc=UTC_TIMESTAMP(6) WHERE removal_id IN(SELECT removal_id FROM subscription_removals WHERE subscription_id=@s)", ("@s", D(s1)));
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "purgeQueued", "second purge not queued");
            lease = await purge.TryClaimAuthenticatedAsync(agent) ?? throw new Exception("FAIL no lease for last site");
            Check(lease.SiteId == first[1].Id && lease.LastSiteOfSubscription, "last site flag");
            Check(await purge.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, GoodReport(first[1])), "last site report rejected");
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "stepDone", "last purge step not done");
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "completed", "removal not completed");
            Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@s", ("@s", D(s1))) == "cancelled" && await Scalar(conn, "SELECT removed_utc IS NOT NULL FROM hosting_subscriptions WHERE subscription_id=@s", ("@s", D(s1))) == "1", "subscription not cancelled");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name LIKE 'hosting.subscription.purge.%' AND outcome='success'") != "0", "purge audit missing");
            Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@s", ("@s", D(s2))) == "active", "other tenant subscription changed");

            // --- A purge lease never survives a missing deprovision: a site that was never removed from IIS is not claimable.
            var e = await AddSite(conn, s3, tenant, "pe", withResources: false);
            await Exec(conn, "INSERT INTO subscription_removals(removal_id,subscription_id,requested_by,state,not_before_utc,created_utc,updated_utc) VALUES(@r,@s,@a,'running',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)); INSERT INTO subscription_removal_steps(removal_id,step_no,site_id,step_kind,state,not_before_utc) VALUES(@r,1,@site,'purgeData','pending',UTC_TIMESTAMP(6))",
                ("@r", D(Guid.NewGuid())), ("@s", D(s3)), ("@a", D(admin)), ("@site", D(e.Id)));
            Check(await on.AdvanceAsync(TimeSpan.Zero) == "purgeNotReady", "purge queued for a site still in IIS");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM subscription_purge_operations WHERE site_id=@s", ("@s", D(e.Id))) == "0" && await purge.TryClaimAuthenticatedAsync(agent) is null, "purge operation for a site still in IIS");
            Console.WriteLine("PASS subscription data deletion: gate, ordering, pacing, lease scope, tenant isolation, consistency check, audit");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@p WHERE server_id='server-a'", ("@p", previousPin));
        }
    }
}
