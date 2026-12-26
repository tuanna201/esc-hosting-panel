using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Customer removal against a disposable MariaDB: flag, role checks, shared customer tenants kept, sub-users go too, cancel, paced removal and final deletion. Fake data only.</summary>
internal static class CustomerRemovalIntegration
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
        var admin = G(); var adminS = G(); var reseller = G(); var cust = G(); var sub = G(); var other = G(); var shared = G(); var plan = G();
        var subOwn = G(); var subShared = G(); var custS = G();
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES
 (@admin,'cr-admin','x','Admin',1,UTC_TIMESTAMP(6)),(@res,'cr-reseller','x','Reseller',1,UTC_TIMESTAMP(6)),
 (@cust,'cr-cust','x','Customer',1,UTC_TIMESTAMP(6)),(@other,'cr-other','x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc,parent_account_id,access_level) VALUES (@sub,'cr-cust-sub','x','Customer',1,UTC_TIMESTAMP(6),@cust,'readonly');
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES
 (@adminS,@admin,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@custS,@cust,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES ('cr-own','CR own',UTC_TIMESTAMP(6)),('cr-shared','CR shared',UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES (@res,'cr-own'),(@admin,'cr-own'),(@cust,'cr-own'),(@sub,'cr-own'),(@cust,'cr-shared'),(@other,'cr-shared');
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES (@plan,'cr-plan','CR plan',5,5,5,5,5,5,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES
 (@subOwn,'cr-own',@plan,'cr-own',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),(@subShared,'cr-shared',@plan,'cr-shared',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
            ("@admin", admin), ("@adminS", adminS), ("@res", reseller), ("@cust", cust), ("@other", other), ("@sub", sub), ("@custS", custS), ("@plan", plan), ("@subOwn", subOwn), ("@subShared", subShared));
        await Exec(conn, "UPDATE subscription_removals SET state='needsAttention' WHERE state IN('queued','running')");
        var A = Guid.Parse(admin); var AS = Guid.Parse(adminS); var C = Guid.Parse(cust);
        var subs = new MariaDbSubscriptionRemovalStore(connectionString);
        var off = new MariaDbResellerRemovalStore(connectionString, subs, enabled: true, customerEnabled: false);
        var store = new MariaDbResellerRemovalStore(connectionString, subs, enabled: false, customerEnabled: true);

        Check((await off.RequestCustomerAsync(A, AS, C, "cr-cust", TimeSpan.Zero))!.Outcome == "disabled", "customer flag off refuses (reseller flag does not enable it)");
        Check(await store.RequestCustomerAsync(Guid.Parse(other), Guid.Parse(G()), C, "cr-cust", TimeSpan.Zero) is null, "non-admin refused");
        Check((await store.RequestCustomerAsync(A, AS, C, "wrong", TimeSpan.Zero))!.Outcome == "confirmMismatch", "typed username must match");
        Check((await store.RequestCustomerAsync(A, AS, Guid.Parse(reseller), "cr-reseller", TimeSpan.Zero))!.Outcome == "notFound", "a reseller is not a customer");
        Check((await store.RequestCustomerAsync(A, AS, Guid.Parse(sub), "cr-cust-sub", TimeSpan.Zero))!.Outcome == "notFound", "a sub-user is not removed on its own");
        var preview = (await store.PreviewCustomerAsync(A, AS, C))!;
        Check(preview.Tenants.Single(t => t.TenantId == "cr-own").Mode == "remove" && preview.Tenants.Single(t => t.TenantId == "cr-shared").Mode == "keep", "preview: own tenant removed, tenant shared with another customer kept");
        Check(preview.SubscriptionCount == 1 && preview.AccountsDeleted == 1, "preview counts: 1 subscription, 1 sub-user");

        var requested = (await store.RequestCustomerAsync(A, AS, C, "cr-cust", TimeSpan.Zero))!;
        Check(requested.Outcome == "requested" && requested.Subscriptions == 1 && requested.Accounts == 1, "request counts");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE account_id IN(@a,@b) AND enabled=1", ("@a", cust), ("@b", sub)) == "0", "customer and sub-user disabled at once");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_sessions WHERE account_id=@a AND revoked_utc IS NULL", ("@a", cust)) == "0", "sessions revoked");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", reseller)) is "True" or "1", "owning reseller untouched");
        Check((await store.RequestCustomerAsync(A, AS, C, "cr-cust", TimeSpan.Zero))!.Outcome == "alreadyRemoving", "duplicate refused");
        Check(await new MariaDbAccountAdminStore(connectionString).SetEnabledAsync(A, AS, C, true) == AccountStateResult.Conflict, "re-enabling during removal refused");
        Check(await store.CancelAsync(A, AS, C) == "cancelled", "cancel before start");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE account_id IN(@a,@b) AND enabled=1", ("@a", cust), ("@b", sub)) == "2", "cancel restores both logins");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='customer.removal.cancelled' AND target_id=@a", ("@a", cust)) == "1", "cancel audited as customer removal");

        Check((await store.RequestCustomerAsync(A, AS, C, "cr-cust", TimeSpan.Zero))!.Outcome == "requested", "second request");
        Check(await store.AdvanceAsync(TimeSpan.Zero, TimeSpan.Zero) == "progress", "worker hands the subscription over");
        Check(await store.CancelAsync(A, AS, C) == "conflict", "cancel refused after start");
        for (var i = 0; i < 30 && await Scalar(conn, "SELECT removal_state FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subOwn)) is not null; i++) await subs.AdvanceAsync(TimeSpan.Zero);
        Check(await store.AdvanceAsync(TimeSpan.Zero, TimeSpan.Zero) == "completed", "customer removal completes");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE account_id IN(@a,@b)", ("@a", cust), ("@b", sub)) == "0", "customer and sub-user deleted");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE tenant_id='cr-own'") == "0", "removed tenant has no owner links left");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE tenant_id='cr-shared' AND account_id=@a", ("@a", other)) == "1", "other customer keeps the shared tenant");
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subOwn)) == "cancelled", "own subscription cancelled");
        Check(await Scalar(conn, "SELECT status FROM hosting_subscriptions WHERE subscription_id=@a", ("@a", subShared)) == "active", "shared subscription untouched");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name IN('customer.removal.requested','customer.removal.completed') AND target_id=@a", ("@a", cust)) == "3", "requests and completion audited");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE account_id=@a", ("@a", reseller)) is "True" or "1", "reseller still active");
        Console.WriteLine("PASS customer removal: own flag, admin-only, role checks, shared tenants kept, sub-users removed, cancel window, final deletion");
    }
}
