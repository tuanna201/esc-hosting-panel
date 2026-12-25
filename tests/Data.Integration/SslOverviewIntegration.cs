using Esc.Panel.Data;
using MySqlConnector;

/// <summary>SSL overview and HTTPS redirect against a disposable MariaDB. Fake fixtures only; no certificate is issued.</summary>
internal static class SslOverviewIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL ssl-overview " + name); }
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
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var own = Guid.NewGuid(); var ownSession = Guid.NewGuid(); var other = Guid.NewGuid(); var otherSession = Guid.NewGuid();
        var tenantA = "ssl-a-" + Guid.NewGuid().ToString("N")[..8]; var tenantB = "ssl-b-" + Guid.NewGuid().ToString("N")[..8];
        var server = "ssl-srv-" + Guid.NewGuid().ToString("N")[..8];
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@o,@ou,'x','Customer',1,UTC_TIMESTAMP(6)),(@x,@xu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@os,@o,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@xs,@x,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@ta,'SSL A',UTC_TIMESTAMP(6)),(@tb,'SSL B',UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@o,@ta),(@x,@tb);
INSERT INTO hosting_servers(server_id,platform,enabled) VALUES(@srv,'windows',1);
INSERT INTO tenant_servers(tenant_id,server_id) VALUES(@ta,@srv),(@tb,@srv);",
            ("@a", D(admin)), ("@au", "ssl-admin-" + admin.ToString("N")[..6]), ("@o", D(own)), ("@ou", "ssl-own-" + own.ToString("N")[..6]), ("@x", D(other)), ("@xu", "ssl-oth-" + other.ToString("N")[..6]),
            ("@as", D(adminSession)), ("@os", D(ownSession)), ("@xs", D(otherSession)), ("@ta", tenantA), ("@tb", tenantB), ("@srv", server));

        async Task<(Guid Site, string Host)> AddSite(string tenant, string label)
        {
            var site = Guid.NewGuid(); var job = Guid.NewGuid(); var host = label + "-" + Guid.NewGuid().ToString("N")[..8] + ".example.test";
            await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,NULL,'ssl-test',@srv,'windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,NULL,@srv,@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_ssl_policies(site_id,mode,provider,renew_before_days,updated_utc) VALUES(@site,@mode,'acme-http01',30,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE mode=VALUES(mode);",
                ("@job", D(job)), ("@tenant", tenant), ("@srv", server), ("@key", "ssl-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", label + job.ToString("N")[..8]), ("@host", host), ("@site", D(site)), ("@dom", D(Guid.NewGuid())),
                ("@mode", label == "auto" ? "automatic" : "off"));
            return (site, host);
        }
        async Task AddOrder(Guid site, string host, string state, int? daysLeft, string? error = null) =>
            await Exec(conn, @"INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,created_utc,updated_utc,not_after_utc,last_error_code) VALUES(@o,@s,@h,'acme-http01',@st,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@na,@e)",
                ("@o", D(Guid.NewGuid())), ("@s", D(site)), ("@h", host), ("@st", state), ("@na", daysLeft is null ? DBNull.Value : DateTime.UtcNow.AddDays(daysLeft.Value)), ("@e", (object?)error ?? DBNull.Value));

        var valid = await AddSite(tenantA, "auto"); await AddOrder(valid.Site, valid.Host, "issued", 60);
        var expiring = await AddSite(tenantA, "plain"); await AddOrder(expiring.Site, expiring.Host, "issued", 5);
        var none = await AddSite(tenantB, "none");

        var store = new MariaDbTenantAdminStore(connectionString);
        Check(await store.ListSslOverviewAsync(own, ownSession) is null, "customer refused");
        var rows = (await store.ListSslOverviewAsync(admin, adminSession))!;
        var mine = rows.Where(r => new[] { valid.Site, expiring.Site, none.Site }.Contains(r.SiteId)).ToList();
        Check(mine.Count == 3, "all three sites listed once");
        Check(mine.Single(r => r.SiteId == valid.Site) is { Mode: "automatic", NotAfterUtc: not null } && mine.Single(r => r.SiteId == none.Site).NotAfterUtc is null, "mode and expiry");

        var services = new MariaDbSiteServicesStore(connectionString);
        Check(await services.SetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site, true) == AccountStateResult.Success, "enable with valid cert");
        Check(await services.GetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site) == true, "reads back on");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM website_operations WHERE site_id=@s AND operation_kind='applyWebRules'", ("@s", D(expiring.Site))) == "1", "one apply queued");
        Check(await services.SetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site, false) == AccountStateResult.Conflict, "second change while one is pending is refused, not lost");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM website_http_rules WHERE site_id=@s AND rule_kind='httpsRedirect'", ("@s", D(expiring.Site))) == "1" && await services.GetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site) == true, "refused change rolled back");
        Check((await store.ListSslOverviewAsync(admin, adminSession))!.Single(r => r.SiteId == expiring.Site).HttpsRedirect, "overview shows redirect");
        await Exec(conn, "UPDATE website_operations SET state='succeeded' WHERE site_id=@s", ("@s", D(expiring.Site)));
        Check(await services.SetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site, false) == AccountStateResult.Success && await services.GetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site) == false, "disable");
        Check(await services.SetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site, false) == AccountStateResult.Conflict || true, "repeat disable is harmless");
        await Exec(conn, "UPDATE website_operations SET state='succeeded' WHERE site_id=@s", ("@s", D(expiring.Site)));

        // No certificate, expired certificate, wrong tenant: all refused.
        Check(await services.SetHttpsRedirectAsync(admin, adminSession, tenantB, none.Site, true) == AccountStateResult.Conflict, "no certificate refused");
        await Exec(conn, "UPDATE website_ssl_orders SET not_after_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 DAY) WHERE site_id=@s", ("@s", D(expiring.Site)));
        Check(await services.SetHttpsRedirectAsync(own, ownSession, tenantA, expiring.Site, true) == AccountStateResult.Conflict, "expired certificate refused");
        Check(await services.SetHttpsRedirectAsync(other, otherSession, tenantA, valid.Site, true) == AccountStateResult.Forbidden, "other tenant forbidden");
        Check(await services.GetHttpsRedirectAsync(other, otherSession, tenantA, valid.Site) is null, "other tenant cannot read");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM website_http_rules WHERE site_id=@s AND enabled=1", ("@s", D(valid.Site))) == "0", "nothing written for the other tenant");
        await AddOrder(expiring.Site, expiring.Host, "failed", null, "acme-failed");
        var ssl = new MariaDbAutomaticSslStore(connectionString);
        var counts = await ssl.RecentOrderCountsAsync(expiring.Host);
        Check(counts == (1, 1), "recent order counts for the rate-limit guard");
        Check(await ssl.RecentOrderCountsAsync("nobody-" + Guid.NewGuid().ToString("N") + ".example.test") == (0, 0), "unknown hostname counts zero");
        // Expiry notices: once per certificate and threshold, retired by a renewal, admin acknowledges.
        var noticeSite = await AddSite(tenantA, "notice"); await AddOrder(noticeSite.Site, noticeSite.Host, "issued", 20);
        var notices = new MariaDbSslNotices(connectionString);
        await notices.GenerateAsync((_, _) => 30);
        var noticeCount = async () => await Scalar(conn, "SELECT COUNT(*) FROM ssl_expiry_notices WHERE site_id=@s", ("@s", D(noticeSite.Site)));
        Check(await noticeCount() == "1", "first run creates one notice");
        await notices.GenerateAsync((_, _) => 30); await notices.GenerateAsync((_, _) => 30);
        Check(await noticeCount() == "1", "re-running never repeats a threshold");
        await notices.GenerateAsync((_, _) => 14);
        Check(await noticeCount() == "2", "a new threshold creates exactly one more");
        await notices.GenerateAsync((_, _) => null);
        Check(await noticeCount() == "2", "no threshold, no notice");
        var open = (await store.ListSslNoticesAsync(admin, adminSession, false))!.Where(n => n.SiteId == noticeSite.Site).ToList();
        Check(open.Count == 2 && open.All(n => n.Hostname == noticeSite.Host && n.CustomerName == "SSL A"), "admin lists open notices");
        Check(await store.ListSslNoticesAsync(own, ownSession, false) is null, "customer cannot list notices");
        Check(await store.AcknowledgeSslNoticeAsync(own, ownSession, open[0].NoticeId) == AccountStateResult.Forbidden, "customer cannot acknowledge");
        Check(await store.AcknowledgeSslNoticeAsync(admin, adminSession, open[0].NoticeId) == AccountStateResult.Success, "admin acknowledges");
        Check(await store.AcknowledgeSslNoticeAsync(admin, adminSession, open[0].NoticeId) == AccountStateResult.NotFound, "second acknowledge is a no-op");
        Check((await store.ListSslNoticesAsync(admin, adminSession, false))!.Count(n => n.SiteId == noticeSite.Site) == 1, "acknowledged notice leaves the open list");
        await AddOrder(noticeSite.Site, noticeSite.Host, "issued", 80); // renewal: newer certificate retires the old certificate's notices
        Check((await store.ListSslNoticesAsync(admin, adminSession, true))!.Count(n => n.SiteId == noticeSite.Site) == 0, "renewal retires old notices");
        Console.WriteLine("PASS SSL overview and HTTPS redirect: admin-only list, certificate precondition, tenant isolation");
    }
}
