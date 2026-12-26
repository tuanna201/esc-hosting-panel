using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Hosting-plan end-date reminders against a disposable MariaDB.</summary>
internal static class PlanExpiryIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL plan-expiry " + name); }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Scalar(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        return (await c.ExecuteScalarAsync())?.ToString();
    }
    private static string D(Guid g) => g.ToString("D");

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid();
        var tenant = "pe-" + Guid.NewGuid().ToString("N")[..8]; var plan = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'PE tenant',UTC_TIMESTAMP(6));
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@t);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES(@p,@pc,'PE plan',5,5,5,5,5,2,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
            ("@t", tenant), ("@a", D(admin)), ("@au", "pe-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "pe-cust-" + cust.ToString("N")[..8]),
            ("@as", D(adminSession)), ("@cs", D(custSession)), ("@p", D(plan)), ("@pc", "pe" + plan.ToString("N")[..10]));

        async Task<Guid> Sub(string name, string status, double? endsInDays)
        {
            var id = Guid.NewGuid();
            await Exec(conn, "INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,status,starts_utc,ends_utc,created_utc,updated_utc) VALUES(@i,@t,@p,@n,@s,DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 400 DAY),@e,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",
                ("@i", D(id)), ("@t", tenant), ("@p", D(plan)), ("@n", name), ("@s", status), ("@e", endsInDays is null ? DBNull.Value : DateTime.UtcNow.AddDays(endsInDays.Value)));
            return id;
        }
        var far = await Sub("pe-far", "active", 200); var soon = await Sub("pe-soon", "active", 6); var open = await Sub("pe-open", "active", null);
        var ended = await Sub("pe-ended", "active", -3); var old = await Sub("pe-old", "active", -90); var susp = await Sub("pe-susp", "suspended", 3);

        var notices = new MariaDbPlanExpiryNotices(connectionString);
        var store = new MariaDbTenantAdminStore(connectionString);
        Check(await store.ListPlanNoticesAsync(cust, custSession, false) is null, "customer refused");
        await notices.GenerateAsync(SslHealth.NoticeThreshold);
        var again = await notices.GenerateAsync(SslHealth.NoticeThreshold);
        Check(again == 0, "idempotent: nothing new on the second run");
        var rows = (await store.ListPlanNoticesAsync(admin, adminSession, false))!.Where(r => r.TenantId == tenant).ToList();
        Check(rows.Count == 2, "only the soon and just-ended plans get a notice");
        Check(rows.Single(r => r.SubscriptionId == soon).ThresholdDays == 7 && rows.Single(r => r.SubscriptionId == ended).ThresholdDays == 0, "buckets 7 and 0");
        Check(rows.All(r => r.SubscriptionId != far && r.SubscriptionId != open && r.SubscriptionId != old && r.SubscriptionId != susp), "far, open-ended, long-ended and suspended plans stay quiet");

        var id = rows.Single(r => r.SubscriptionId == soon).NoticeId;
        Check(await store.AcknowledgePlanNoticeAsync(cust, custSession, id) == AccountStateResult.Forbidden, "customer cannot acknowledge");
        Check(await store.AcknowledgePlanNoticeAsync(admin, adminSession, id) == AccountStateResult.Success, "admin acknowledges");
        Check(await store.AcknowledgePlanNoticeAsync(admin, adminSession, id) == AccountStateResult.NotFound, "second acknowledge finds nothing");
        Check((await store.ListPlanNoticesAsync(admin, adminSession, false))!.All(r => r.NoticeId != id), "acknowledged hidden by default");
        Check((await store.ListPlanNoticesAsync(admin, adminSession, true))!.Any(r => r.NoticeId == id), "visible with all=true");

        // Renewal (new end date) retires the old notice and starts a fresh cycle.
        await Exec(conn, "UPDATE hosting_subscriptions SET ends_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 200 DAY) WHERE subscription_id=@i", ("@i", D(soon)));
        Check((await store.ListPlanNoticesAsync(admin, adminSession, true))!.All(r => r.SubscriptionId != soon), "renewed plan no longer listed");
        // Cancelling retires too.
        await Exec(conn, "UPDATE hosting_subscriptions SET status='cancelled' WHERE subscription_id=@i", ("@i", D(ended)));
        Check((await store.ListPlanNoticesAsync(admin, adminSession, true))!.All(r => r.SubscriptionId != ended), "inactive plan no longer listed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM plan_expiry_notices WHERE subscription_id=@i", ("@i", D(soon))) == "1", "history row kept");
        Console.WriteLine("PASS plan expiry reminders: thresholds, idempotence, acknowledge, renewal retires, admin-only");
    }
}
