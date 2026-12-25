using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Reseller removal against a disposable MariaDB: blocking rules, access revocation, shared tenants kept, cancel, paced fan-out and final deletion. Fake data only.</summary>
internal static class ResellerRemovalIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static async Task<string?> Scalar(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        return (await c.ExecuteScalarAsync())?.ToString();
    }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        string G() => Guid.NewGuid().ToString("D");
        var admin = G(); var adminS = G(); var other = G(); var otherS = G();
        var r1 = G(); var r2 = G(); var r3 = G(); var ca = G(); var cb = G(); var cc = G(); var c3 = G();
        var r1s = G(); var cas = G(); var plan = G();
        var subA = G(); var subB = G(); var sub3 = G();
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES
 (@admin,'rr-admin','x','Admin',1,UTC_TIMESTAMP(6)),(@other,'rr-other','x','Customer',1,UTC_TIMESTAMP(6)),
 (@r1,'rr-reseller1','x','Reseller',1,UTC_TIMESTAMP(6)),(@r2,'rr-reseller2','x','Reseller',1,UTC_TIMESTAMP(6)),(@r3,'rr-reseller3','x','Reseller',1,UTC_TIMESTAMP(6)),
 (@ca,'rr-custa','x','Customer',1,UTC_TIMESTAMP(6)),(@cb,'rr-custb','x','Customer',1,UTC_TIMESTAMP(6)),(@cc,'rr-custab','x','Customer',1,UTC_TIMESTAMP(6)),(@c3,'rr-cust3','x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES
 (@adminS,@admin,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@otherS,@other,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),
 (@r1s,@r1,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cas,@ca,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES ('rr-tenant-a','RR A',UTC_TIMESTAMP(6)),('rr-tenant-b','RR B (shared)',UTC_TIMESTAMP(6)),('rr-tenant-3','RR 3',UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES (@r1,'rr-tenant-a'),(@r1,'rr-tenant-b'),(@r2,'rr-tenant-b'),(@r3,'rr-tenant-3'),
 (@ca,'rr-tenant-a'),(@cb,'rr-tenant-b'),(@cc,'rr-tenant-a'),(@cc,'rr-tenant-b'),(@c3,'rr-tenant-3');
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES (@plan,'rr-plan','RR plan',5,5,5,5,5,5,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES
 (@subA,'rr-tenant-a',@plan,'rr-a',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),(@subB,'rr-tenant-b',@plan,'rr-b',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),(@sub3,'rr-tenant-3',@plan,'rr-3',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
            ("@admin", admin), ("@adminS", adminS), ("@other", other), ("@otherS", otherS), ("@r1", r1), ("@r2", r2), ("@r3", r3), ("@ca", ca), ("@cb", cb), ("@cc", cc), ("@c3", c3),
            ("@r1s", r1s), ("@cas", cas), ("@plan", plan), ("@subA", subA), ("@subB", subB), ("@sub3", sub3));
        // Removals left running by earlier fixtures would pin the single-lane subscription worker; park them.
        await Exec(conn, "UPDATE subscription_removals SET state='needsAttention' WHERE state IN('queued','running')");
        var A = Guid.Parse(admin); var AS = Guid.Parse(adminS); var R1 = Guid.Parse(r1); var R3 = Guid.Parse(r3);
        var subs = new MariaDbSubscriptionRemovalStore(connectionString);
        var off = new MariaDbResellerRemovalStore(connectionString, subs, enabled: false);
        var store = new MariaDbResellerRemovalStore(connectionString, subs, enabled: true);

        Check((await off.RequestAsync(A, AS, R1, "rr-reseller1", TimeSpan.Zero))!.Outcome == "disabled", "flag off refuses");
        Check(await store.RequestAsync(Guid.Parse(other), Guid.Parse(otherS), R1, "rr-reseller1", TimeSpan.Zero) is null, "non-admin refused");
        Check(await store.PreviewAsync(Guid.Parse(other), Guid.Parse(otherS), R1) is null, "non-admin preview refused");
        Check((await store.RequestAsync(A, AS, R1, "wrong-name", TimeSpan.Zero))!.Outcome == "confirmMismatch", "typed username must match");
        Check((await store.RequestAsync(A, AS, Guid.Parse(ca), "rr-custa", TimeSpan.Zero))!.Outcome == "notFound", "a customer account is not a reseller");
        var preview = (await store.PreviewAsync(A, AS, R1))!;
        Check(preview.Tenants.Count == 2 && preview.Tenants.Single(t => t.TenantId == "rr-tenant-b").Mode == "keep" && preview.Tenants.Single(t => t.TenantId == "rr-tenant-a").Mode == "remove", "preview keeps the shared tenant");
        Check(preview.SubscriptionCount == 1 && preview.AccountsDeleted == 1 && preview.AccountsUnlinked == 1, "preview counts: 1 subscription, 1 login deleted, 1 unlinked");

        // Cancel before anything was handed over restores access.
        var cancelFirst = (await store.RequestAsync(A, AS, R3, "rr-reseller3", TimeSpan.Zero))!;
        Check(cancelFirst.Outcome == "requested", "request for reseller 3");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", c3)) is "False" or "0", "customer login disabled at request");
        Check((await store.RequestAsync(A, AS, R3, "rr-reseller3", TimeSpan.Zero))!.Outcome == "alreadyRemoving", "duplicate request refused");
        var accounts = new MariaDbAccountAdminStore(connectionString);
        Check(await accounts.SetEnabledAsync(A, AS, R3, true) == AccountStateResult.Conflict, "re-enabling the reseller during removal refused");
        Check(await accounts.SetEnabledAsync(A, AS, Guid.Parse(c3), true) == AccountStateResult.Conflict, "re-enabling the customer login during removal refused");
        Check(await store.CancelAsync(Guid.Parse(other), Guid.Parse(otherS), R3) is null, "non-admin cancel refused");
        Check(await store.CancelAsync(A, AS, R3) == "cancelled", "cancel before start");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", r3)) is "True" or "1", "reseller access restored after cancel");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", c3)) is "True" or "1", "customer login restored after cancel");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='reseller.removal.cancelled' AND target_id=@a", ("@a", r3)) == "1", "cancel audited");

        // A running provisioning job on a subscription that would be removed blocks the request.
        await Exec(conn, "INSERT INTO provisioning_jobs(job_id,tenant_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc,subscription_id) VALUES(@j,'rr-tenant-3','x','server-a','windows',1,'rr-busy',REPEAT('a',64),'rr-busy','rr-busy.example.test',80,'queued',UTC_TIMESTAMP(6),@s)", ("@j", G()), ("@s", sub3));
        Check((await store.RequestAsync(A, AS, R3, "rr-reseller3", TimeSpan.Zero))!.Outcome == "conflict", "busy provisioning job blocks the removal");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", r3)) is "True" or "1", "blocked request changes nothing");

        // Full run for reseller 1 (tenant A removed, shared tenant B kept, customer in both tenants only unlinked).
        var result = (await store.RequestAsync(A, AS, R1, "rr-reseller1", TimeSpan.Zero))!;
        Check(result.Outcome == "requested" && result.Subscriptions == 1 && result.SkippedTenants == 1 && result.Accounts == 1, "request counts");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_sessions WHERE account_id IN(@a,@b) AND revoked_utc IS NULL", ("@a", r1), ("@b", ca)) == "0", "sessions of reseller and customer revoked");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", cb)) is "True" or "1", "customer of the shared tenant untouched");
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subB)) == "active", "shared tenant subscription untouched");
        var status = (await store.StatusAsync(A, AS, R1)).Status!;
        Check(status.State == "queued" && status.CanCancel && status.SubscriptionsTotal == 1, "status before worker");
        Check(await store.AdvanceAsync(TimeSpan.Zero, TimeSpan.Zero) == "progress", "worker hands the subscription to the removal queue");
        Check(await Scalar(conn, "SELECT removal_state FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subA)) == "queued", "subscription removal queued");
        Check(await store.CancelAsync(A, AS, R1) == "conflict", "cancel refused after the first subscription started");
        // Earlier tests may have left removals of their own in the queue; run the worker until ours is done.
        for (var i = 0; i < 30 && await Scalar(conn, "SELECT removal_state FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subA)) is not null; i++) await subs.AdvanceAsync(TimeSpan.Zero);
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subA)) == "cancelled", "subscription removal completes (no websites)");
        Check(await store.AdvanceAsync(TimeSpan.Zero, TimeSpan.Zero) == "completed", "reseller removal completes");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE account_id IN(@a,@b)", ("@a", r1), ("@b", ca)) == "0", "reseller and exclusive customer login deleted");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE account_id=@a", ("@a", r1)) == "0", "reseller assignments removed");
        Check(await Scalar(conn, "SELECT GROUP_CONCAT(tenant_id) FROM account_tenants WHERE account_id=@a", ("@a", cc)) == "rr-tenant-b", "shared customer keeps only the kept tenant");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE account_id=@a AND tenant_id='rr-tenant-b'", ("@a", r2)) == "1", "other reseller keeps the shared tenant");
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subA)) == "cancelled", "removed tenant subscription cancelled");
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subB)) == "active", "kept tenant subscription still active");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name IN('reseller.removal.requested','reseller.removal.completed') AND target_id=@a", ("@a", r1)) == "2", "request and completion audited");
        Check((await store.StatusAsync(A, AS, R1)).Status!.State == "completed", "status completed");
        Check(await store.AdvanceAsync(TimeSpan.Zero, TimeSpan.Zero) is null, "nothing left to do");
        Console.WriteLine("PASS reseller removal: flag, admin-only, typed confirmation, shared tenants kept, access revoked, cancel window, paced fan-out and final deletion");
    }
}
