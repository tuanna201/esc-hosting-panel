using System.Security.Cryptography;
using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Several FTPS accounts per website against a disposable MariaDB: validation, tenant isolation, quota, Agent lease, one-time password, bulk actions, removal.</summary>
internal static class FtpAccountsIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL ftp accounts " + name); }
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
        using var protector = new TransferSecretProtector(RandomNumberGenerator.GetBytes(32), 1);
        var secrets = new MariaDbTransferSecretStore(connectionString, protector);
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var tenant = "ftp-t-" + Guid.NewGuid().ToString("N")[..8]; var other = "ftp-o-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid(); var plan = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        // Operations left over from earlier tests must not be claimed instead of ours.
        await Exec(conn, "UPDATE website_operations SET state='needsAttention' WHERE state='queued'");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT IGNORE INTO tenant_servers(tenant_id,server_id) VALUES(@t,'server-a'),(@o,'server-a');
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Ftp',UTC_TIMESTAMP(6)),(@o,'Other',UTC_TIMESTAMP(6));
INSERT IGNORE INTO tenant_servers(tenant_id,server_id) VALUES(@t,'server-a'),(@o,'server-a');
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@o);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,created_utc,updated_utc)
 VALUES(@p,@pc,'Ftp plan',5,5,5,5,5,2,1000,1000,100,7,0,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));",
                ("@pin", pin), ("@t", tenant), ("@o", other), ("@a", D(admin)), ("@au", "ftp-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "ftp-cust-" + cust.ToString("N")[..8]),
                ("@as", D(adminSession)), ("@cs", D(custSession)), ("@p", D(plan)), ("@pc", "fp" + plan.ToString("N")[..10]));

            async Task<Guid> AddSite(string tenantId, Guid? subscription)
            {
                var site = Guid.NewGuid(); var job = Guid.NewGuid();
                await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,@sub,'ftp-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,@sub,'server-a',@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_hosting_settings(site_id,document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc) VALUES(@site,'httpdocs','static',NULL,0,0,UTC_TIMESTAMP(6));",
                    ("@job", D(job)), ("@tenant", tenantId), ("@sub", subscription is null ? null : D(subscription.Value)), ("@key", "ftp-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", "f" + job.ToString("N")[..10]), ("@host", "f" + job.ToString("N")[..8] + ".example.test"), ("@site", D(site)), ("@dom", D(Guid.NewGuid())));
                return site;
            }
            async Task<WebsiteOperationLease?> Claim() => await leases.TryClaimAuthenticatedAsync(agent);
            async Task<bool> Finish(WebsiteOperationLease l, bool ok = true) => await leases.CompleteAuthenticatedAsync(agent, l.OperationId, l.LeaseToken, ok);

            var site = await AddSite(tenant, null);
            var foreign = await AddSite(other, null);

            // --- Validation: names, homes and permissions are refused before anything is stored.
            Check(await Throws<ArgumentException>(() => services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "admin", "", "read", true)), "reserved login accepted");
            Check(await Throws<ArgumentException>(() => services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "okname", "../x", "read", true)), "traversal home accepted");
            Check(await Throws<ArgumentException>(() => services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "okname", "C:/x", "read", true)), "drive home accepted");
            Check(await Throws<ArgumentException>(() => services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "okname", "", "write", true)), "bad permission accepted");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_transfer_access WHERE site_id=@s", ("@s", D(site))) == "0", "invalid input stored a row");

            // --- Create two accounts: they share one reserved port, home and permission are kept.
            var a = await services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "shopweb", "/uploads/", "readwrite", true);
            var b = await services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "reportro", "reports", "read", false);
            Check(a.Result == AccountStateResult.Success && b.Result == AccountStateResult.Success, "create failed " + a.Result + " " + b.Result);
            Check(await Scalar(conn, "SELECT COUNT(DISTINCT listen_port) FROM website_transfer_access WHERE site_id=@s AND protocol='ftp'", ("@s", D(site))) == "1", "accounts do not share one port");
            Check(await Scalar(conn, "SELECT home_dir FROM website_transfer_access WHERE access_id=@i", ("@i", D(a.AccessId))) == "uploads", "home not normalized");
            Check((await services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "SHOPWEB", "", "read", false)).Result == AccountStateResult.Conflict, "duplicate login (case) accepted");
            Check((await services.CreateFtpAccountAsync(admin, adminSession, other, site, "intruder", "", "read", false)).Result == AccountStateResult.NotFound, "site reachable through another tenant");

            // --- Tenant isolation: a customer of another tenant can neither list nor change these accounts.
            Check((await services.CreateFtpAccountAsync(cust, custSession, tenant, site, "stranger", "", "read", false)).Result == AccountStateResult.Forbidden, "foreign customer created an account");
            Check((await services.ApplyFtpBulkAsync(cust, custSession, tenant, site, "remove", [a.AccessId])).Result == AccountStateResult.Forbidden, "foreign customer removed an account");
            Check((await services.ApplyFtpBulkAsync(admin, adminSession, other, foreign, "disable", [a.AccessId])).Items[0].Outcome == "notFound", "account of another website reachable by id");
            Check(await services.UpdateFtpAccountAsync(admin, adminSession, other, foreign, a.AccessId, "x", "read") == AccountStateResult.NotFound, "account of another website updated");

            var list = await services.ListTransferAccessAsync(admin, adminSession, tenant, site);
            Check(list is { Count: 2 } && list.Any(x => x.LoginName == "shopweb" && x.HomeDir == "uploads" && x.Permission == "readwrite" && x.Enabled && x.PasswordPending && !x.PasswordIssued)
                && list.Any(x => x.LoginName == "reportro" && x.Permission == "read" && !x.Enabled && !x.PasswordPending), "list lacks home, permission or password state");

            // --- Agent lease carries the whole desired state; only the new enabled account gets a password.
            var lease = await Claim();
            Check(lease is not null && lease.Kind == "syncTransfer" && lease.SiteId == site && lease.TransferAccess.Count == 2, "lease missing");
            var la = lease!.TransferAccess.Single(x => x.LoginName == "shopweb"); var lb = lease.TransferAccess.Single(x => x.LoginName == "reportro");
            Check(la.IssuePassword && la.HomeDir == "uploads" && la.Permission == "readwrite" && !lb.IssuePassword && lb.Permission == "read" && !lb.Enabled && !la.Remove, "lease fields wrong");
            Check(await secrets.StoreGeneratedCredentialAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, la.AccessId, "Generated-Pass-123456"), "credential not stored");
            Check(await Finish(lease), "complete failed");
            var afterIssue = await services.ListTransferAccessAsync(admin, adminSession, tenant, site);
            Check(afterIssue!.Single(x => x.LoginName == "shopweb") is { PasswordPending: false, PasswordIssued: true }, "password pending not cleared");
            var reveal = await secrets.RevealOnceAsync(admin, adminSession, tenant, site, la.AccessId);
            Check(reveal.Result == AccountStateResult.Success && reveal.Password == "Generated-Pass-123456", "reveal failed");
            Check((await secrets.RevealOnceAsync(admin, adminSession, tenant, site, la.AccessId)).Result != AccountStateResult.Success, "password revealed twice");
            Check((await secrets.RevealOnceAsync(cust, custSession, tenant, site, la.AccessId)).Result == AccountStateResult.Forbidden, "foreign customer revealed a password");

            // --- A later sync does not reissue passwords.
            Check(await services.UpdateFtpAccountAsync(admin, adminSession, tenant, site, la.AccessId, "uploads/2026", "read") == AccountStateResult.Success, "update failed");
            var lease2 = await Claim();
            Check(lease2 is not null && lease2.TransferAccess.All(x => !x.IssuePassword) && lease2.TransferAccess.Single(x => x.LoginName == "shopweb").HomeDir == "uploads/2026", "update reissued a password or lost the home");
            Check(await Finish(lease2!), "complete 2 failed");

            // --- Bulk: enable issues a password the first time, reset only works on enabled accounts, disable drops the pending secret.
            var enable = await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "enable", [b.AccessId, la.AccessId]);
            Check(enable.Items.Single(x => x.AccessId == b.AccessId).Outcome == "queued" && enable.Items.Single(x => x.AccessId == la.AccessId).Outcome == "unchanged", "enable outcomes wrong");
            var lease3 = await Claim();
            Check(lease3 is not null && lease3.TransferAccess.Single(x => x.LoginName == "reportro") is { Enabled: true, IssuePassword: true }, "first enable did not request a password");
            Check(await secrets.StoreGeneratedCredentialAuthenticatedAsync(agent, lease3!.OperationId, lease3.LeaseToken, b.AccessId, "Second-Generated-9876"), "second credential not stored");
            Check(await Finish(lease3!), "complete 3 failed");
            var reset = await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "resetPassword", [la.AccessId]);
            Check(reset.Items[0].Outcome == "queued", "reset not queued");
            var lease4 = await Claim();
            Check(lease4 is not null && lease4.TransferAccess.Single(x => x.LoginName == "shopweb").IssuePassword && !lease4.TransferAccess.Single(x => x.LoginName == "reportro").IssuePassword, "reset did not target one account");
            Check(await Finish(lease4!), "complete 4 failed");
            var off = await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "disable", [b.AccessId]);
            Check(off.Items[0].Outcome == "queued" && (await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "resetPassword", [b.AccessId])).Items[0].Outcome == "disabled", "reset of a disabled account allowed");
            Check(await Throws<ArgumentException>(() => services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "drop", [b.AccessId])), "unknown bulk action accepted");
            Check(await Throws<ArgumentException>(() => services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "remove", [b.AccessId, b.AccessId])), "duplicate ids accepted");
            var lease5 = await Claim();
            Check(lease5 is not null && !lease5.TransferAccess.Single(x => x.LoginName == "reportro").Enabled, "disable not leased");
            Check(await Finish(lease5!), "complete 5 failed");

            // --- Removal: the Agent is told to delete, and the panel row goes only after a verified completion.
            Check((await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "remove", [b.AccessId])).Items[0].Outcome == "queued", "remove not queued");
            var removing = (await services.ListTransferAccessAsync(admin, adminSession, tenant, site))!.Single(x => x.LoginName == "reportro");
            Check(removing is { Removing: true, Enabled: false }, "removing state not visible");
            var lease6 = await Claim();
            Check(lease6 is not null && lease6.TransferAccess.Single(x => x.LoginName == "reportro").Remove, "removal not leased");
            Check(await Finish(lease6!, ok: false), "failed completion rejected");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_transfer_access WHERE access_id=@i", ("@i", D(b.AccessId))) == "1", "row deleted although the Agent did not verify");
            Check((await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "enable", [b.AccessId])).Items[0].Outcome == "removing", "removing account was re-enabled");
            await Exec(conn, "UPDATE website_operations SET state='superseded' WHERE site_id=@s AND state='needsAttention'", ("@s", D(site)));
            await services.ApplyFtpBulkAsync(admin, adminSession, tenant, site, "disable", [la.AccessId]); // forces a fresh sync
            var lease7 = await Claim();
            Check(lease7 is not null && lease7.TransferAccess.Single(x => x.LoginName == "reportro").Remove, "removal not retried");
            Check(await Finish(lease7!), "complete 7 failed");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_transfer_access WHERE access_id=@i", ("@i", D(b.AccessId))) == "0", "removed account row remains");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM transfer_one_time_secrets WHERE access_id=@i", ("@i", D(b.AccessId))) == "0", "removed account secret remains");
            // The login can be used again afterwards.
            Check((await services.CreateFtpAccountAsync(admin, adminSession, tenant, site, "reportro", "", "read", false)).Result == AccountStateResult.Success, "login not reusable after removal");

            // --- Audit trail without passwords.
            Check(long.Parse((await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name LIKE 'ftp.account.%' AND actor_id=@a", ("@a", D(admin))))!) >= 8, "actions not audited");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE target_id LIKE '%Generated-Pass%' OR correlation_id LIKE '%Generated-Pass%'") == "0", "password in audit log");

            // --- Plan quota counts every account of the website.
            var quotaSub = Guid.NewGuid();
            await Exec(conn, "INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,starts_utc,created_utc,updated_utc) VALUES(@i,@t,@p,'ftp-quota',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))", ("@i", D(quotaSub)), ("@t", tenant), ("@p", D(plan)));
            var limited = await AddSite(tenant, quotaSub);
            Check((await services.CreateFtpAccountAsync(admin, adminSession, tenant, limited, "limone", "", "read", false)).Result == AccountStateResult.Success
                && (await services.CreateFtpAccountAsync(admin, adminSession, tenant, limited, "limtwo", "", "read", false)).Result == AccountStateResult.Success
                && (await services.CreateFtpAccountAsync(admin, adminSession, tenant, limited, "limthree", "", "read", false)).Result == AccountStateResult.Conflict, "plan quota not enforced");
            Console.WriteLine("PASS multiple FTPS accounts: validation, isolation, Agent lease, one-time password, bulk actions, removal, quota, audit");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@p WHERE server_id='server-a'", ("@p", previousPin));
        }
    }
}
