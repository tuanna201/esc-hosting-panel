using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Add-on services: admin-only catalog, assignment, and effective limits (flag off = plan only).</summary>
internal static class AddonIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL addons " + name); }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }
    private static string D(Guid g) => g.ToString("D");

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid();
        var tenant = "ad-" + Guid.NewGuid().ToString("N")[..8]; var plan = Guid.NewGuid(); var sub = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'AD tenant',UTC_TIMESTAMP(6));
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@t);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,allow_php,allow_aspnet,allow_ssl,created_utc,updated_utc)
 VALUES(@p,@pc,'AD plan',5,5,5,5,5,2,1000,1000,100,7,0,0,0,1,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,status,starts_utc,ends_utc,created_utc,updated_utc) VALUES(@s,@t,@p,'ad-sub','active',DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 DAY),NULL,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
            ("@t", tenant), ("@a", D(admin)), ("@au", "ad-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "ad-cust-" + cust.ToString("N")[..8]),
            ("@as", D(adminSession)), ("@cs", D(custSession)), ("@p", D(plan)), ("@pc", "ad" + plan.ToString("N")[..10]), ("@s", D(sub)));

        var store = new MariaDbAddonStore(connectionString);
        var limits = new AddonLimits(2, 0, 3, 0, 0, 0, 500, 0, 0, true, false, true);
        var code = "extra-" + Guid.NewGuid().ToString("N")[..8];

        Check(await store.ListAsync(cust, custSession) is null, "customer cannot list");
        Check((await store.SaveAsync(cust, custSession, null, code, "Extra", true, limits)).Result == AccountStateResult.Forbidden, "customer cannot create");
        var threw = false;
        try { await store.SaveAsync(admin, adminSession, null, "bad code!", "Extra", true, limits); } catch (ArgumentException) { threw = true; }
        Check(threw, "invalid code rejected");
        threw = false;
        try { await store.SaveAsync(admin, adminSession, null, code, "Empty", true, new AddonLimits(0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, false)); } catch (ArgumentException) { threw = true; }
        Check(threw, "an add-on that adds nothing is rejected");

        var (created, addonId) = await store.SaveAsync(admin, adminSession, null, code, "Extra", true, limits);
        Check(created == AccountStateResult.Success && addonId != Guid.Empty, "admin creates");
        Check((await store.SaveAsync(admin, adminSession, null, code, "Again", true, limits)).Result == AccountStateResult.Conflict, "duplicate code conflicts");
        Check((await store.SaveAsync(admin, adminSession, Guid.NewGuid(), "other-" + code, "X", true, limits)).Result == AccountStateResult.NotFound, "update of unknown add-on");
        Check((await store.ListAsync(admin, adminSession))!.Any(a => a.AddonId == addonId && a.Subscriptions == 0), "listed");

        Check(await store.SetForSubscriptionAsync(cust, custSession, sub, [new(addonId, 1)]) == AccountStateResult.Forbidden, "customer cannot assign");
        Check(await store.SetForSubscriptionAsync(admin, adminSession, Guid.NewGuid(), [new(addonId, 1)]) == AccountStateResult.NotFound, "unknown subscription");
        Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(Guid.NewGuid(), 1)]) == AccountStateResult.NotFound, "unknown add-on");
        threw = false;
        try { await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(addonId, 21)]); } catch (ArgumentException) { threw = true; }
        Check(threw, "quantity above 20 rejected");
        Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(addonId, 3)]) == AccountStateResult.Success, "assign x3");
        Check((await store.ForSubscriptionAsync(admin, adminSession, sub))!.Single().Quantity == 3, "assignment stored");

        async Task<HostingQuota> Quota()
        {
            await using var tx = await conn.BeginTransactionAsync();
            var q = await MariaDbHostingQuota.LockSubscriptionAsync(conn, tx, tenant, sub, default);
            await tx.CommitAsync();
            return q!;
        }

        Environment.SetEnvironmentVariable("ESC_PANEL_ADDONS", null);
        var off = await Quota();
        Check(off.MaxWebsites == 5 && off.DiskQuotaMb == 1000 && !off.AllowPhp && !off.AllowSsl, "flag off: plan limits only");

        Environment.SetEnvironmentVariable("ESC_PANEL_ADDONS", "1");
        try
        {
            var on = await Quota();
            Check(on.MaxWebsites == 11 && on.MaxDatabasesPerSite == 14 && on.DiskQuotaMb == 2500 && on.MaxDomainsPerSite == 5, "flag on: plan + extra x quantity");
            Check(on.AllowPhp && on.AllowAspnet && on.AllowSsl, "flag on: permissions granted by add-on, plan permissions kept");

            Check((await store.SaveAsync(admin, adminSession, addonId, code, "Extra", false, limits)).Result == AccountStateResult.Success, "disable add-on");
            var disabled = await Quota();
            Check(disabled.MaxWebsites == 5 && !disabled.AllowPhp, "disabled add-on stops counting");
            Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(addonId, 3)]) == AccountStateResult.Success, "an already assigned disabled add-on can be kept");

            var (_, huge) = await store.SaveAsync(admin, adminSession, null, "huge-" + code, "Huge", true, new AddonLimits(1000, 0, 0, 0, 0, 0, 10_485_760, 0, 0, false, false, false));
            Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(huge, 20)]) == AccountStateResult.Success, "assign huge");
            var capped = await Quota();
            Check(capped.MaxWebsites == 20005 && capped.DiskQuotaMb == 1000 + 20 * 10_485_760, "large sums stay within column range");

            var (_, other) = await store.SaveAsync(admin, adminSession, null, "off-" + code, "Off", false, limits);
            Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, [new(other, 1)]) == AccountStateResult.Conflict, "a disabled add-on cannot be newly assigned");
        }
        finally { Environment.SetEnvironmentVariable("ESC_PANEL_ADDONS", null); }

        Check(await store.SetForSubscriptionAsync(admin, adminSession, sub, []) == AccountStateResult.Success, "clear assignments");
        Console.WriteLine("PASS add-on services: admin-only, validation, assignment, effective limits, flag off, disabled add-ons, range caps");
    }
}
