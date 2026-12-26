using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Password-protected directories against a disposable MariaDB: validation, HTTPS precondition, tenant isolation, hashes only, Agent lease, limits, audit.</summary>
internal static class ProtectedDirsIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL protected dirs " + name); }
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
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var tenant = "pd-t-" + Guid.NewGuid().ToString("N")[..8]; var other = "pd-o-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        await Exec(conn, "UPDATE website_operations SET state='needsAttention' WHERE state='queued'");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Pd',UTC_TIMESTAMP(6)),(@o,'Other',UTC_TIMESTAMP(6));
INSERT IGNORE INTO tenant_servers(tenant_id,server_id) VALUES(@t,'server-a'),(@o,'server-a');
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@o);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));",
                ("@pin", pin), ("@t", tenant), ("@o", other), ("@a", D(admin)), ("@au", "pd-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "pd-cust-" + cust.ToString("N")[..8]),
                ("@as", D(adminSession)), ("@cs", D(custSession)));

            async Task<Guid> AddSite(string tenantId, bool https)
            {
                var site = Guid.NewGuid(); var job = Guid.NewGuid();
                await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,NULL,'pd-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,NULL,'server-a',@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_hosting_settings(site_id,document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc) VALUES(@site,'httpdocs','static',NULL,0,0,UTC_TIMESTAMP(6));",
                    ("@job", D(job)), ("@tenant", tenantId), ("@key", "pd-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", "p" + job.ToString("N")[..10]),
                    ("@host", "p" + job.ToString("N")[..10] + ".invalid"), ("@site", D(site)), ("@dom", D(Guid.NewGuid())));
                if (https)
                    await Exec(conn, "INSERT INTO website_ssl_orders(order_id,site_id,hostname,provider,state,not_after_utc,created_utc,updated_utc) VALUES(@id,@site,@host,'acme-http01','issued',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 DAY),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",
                        ("@id", D(Guid.NewGuid())), ("@site", D(site)), ("@host", "p" + job.ToString("N")[..10] + ".invalid"));
                return site;
            }
            async Task<WebsiteOperationLease?> Claim() => await leases.TryClaimAuthenticatedAsync(agent);
            async Task<bool> Finish(WebsiteOperationLease l, bool ok = true) => await leases.CompleteAuthenticatedAsync(agent, l.OperationId, l.LeaseToken, ok);

            var site = await AddSite(tenant, true);
            var plain = await AddSite(tenant, false);
            var foreign = await AddSite(other, true);

            // --- Validation and the HTTPS precondition.
            Check(await Throws<ArgumentException>(() => services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "../x", null)), "traversal accepted");
            Check(await Throws<ArgumentException>(() => services.CreateProtectedDirAsync(admin, adminSession, tenant, site, ".well-known/acme-challenge", null)), "ACME folder accepted");
            Check(await Throws<ArgumentException>(() => services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "", null)), "document root accepted");
            Check(await Throws<ArgumentException>(() => services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "ok", "bad\"realm")), "bad realm accepted");
            Check((await services.CreateProtectedDirAsync(admin, adminSession, tenant, plain, "private", null)).Result == AccountStateResult.Conflict, "protection offered without HTTPS");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_protected_dirs WHERE site_id IN (@s,@p)", ("@s", D(site)), ("@p", D(plain))) == "0", "invalid input stored a row");

            // --- Create: normalized, default realm, duplicate (case-insensitive) refused, syncs to the Agent.
            var dir = await services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "/Members/Private/", null);
            Check(dir.Result == AccountStateResult.Success, "create failed " + dir.Result);
            Check(await Scalar(conn, "SELECT dir_path FROM website_protected_dirs WHERE dir_id=@i", ("@i", D(dir.DirId))) == "Members/Private", "path not normalized");
            Check((await services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "members/private", "x")).Result == AccountStateResult.Conflict, "duplicate path accepted");

            // --- Tenant isolation.
            Check((await services.CreateProtectedDirAsync(cust, custSession, tenant, site, "stranger", null)).Result == AccountStateResult.Forbidden, "foreign customer created a directory");
            Check((await services.CreateProtectedDirAsync(admin, adminSession, other, site, "stranger", null)).Result == AccountStateResult.NotFound, "site reachable through another tenant");
            Check((await services.SetProtectedDirUserAsync(cust, custSession, tenant, site, dir.DirId, "intruder", "Intruder-Pass-1")).Result == AccountStateResult.Forbidden, "foreign customer added a user");
            Check((await services.SetProtectedDirUserAsync(admin, adminSession, other, foreign, dir.DirId, "intruder", "Intruder-Pass-1")).Result == AccountStateResult.NotFound, "directory of another website reachable by id");
            Check(await services.DeleteProtectedDirAsync(admin, adminSession, other, foreign, dir.DirId) == AccountStateResult.NotFound, "directory of another website removed by id");
            Check(await services.ListProtectedDirsAsync(cust, custSession, tenant, site) is null, "foreign customer listed directories");

            // --- Users: only the hash is stored; a repeat replaces the password; limits and validation.
            Check(await Throws<ArgumentException>(() => services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, dir.DirId, "bad:name", "Long-Enough-Pass1")), "colon in login accepted");
            Check(await Throws<ArgumentException>(() => services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, dir.DirId, "bob", "short")), "short password accepted");
            var bob = await services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, dir.DirId, "Bob", "Bobs-Secret-123");
            Check(bob.Result == AccountStateResult.Success, "add user failed");
            var stored = await Scalar(conn, "SELECT password_hash FROM website_protected_dir_users WHERE user_id=@u", ("@u", D(bob.UserId)));
            Check(stored is not null && stored.StartsWith("pbkdf2-sha256$", StringComparison.Ordinal) && !stored.Contains("Secret") && ProtectedDirectoryHash.Verify("Bobs-Secret-123", stored), "password not stored as a hash");
            var again = await services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, dir.DirId, "bob", "New-Secret-4567");
            Check(again.Result == AccountStateResult.Success && again.UserId == bob.UserId, "same login (case) created a second user");
            var replaced = await Scalar(conn, "SELECT password_hash FROM website_protected_dir_users WHERE user_id=@u", ("@u", D(bob.UserId)));
            Check(replaced != stored && ProtectedDirectoryHash.Verify("New-Secret-4567", replaced!) && !ProtectedDirectoryHash.Verify("Bobs-Secret-123", replaced!), "password not replaced");

            // --- The Agent lease carries the whole desired state (hashes, never passwords).
            var lease = await Claim();
            Check(lease is not null && lease.Kind == "syncDirAuth" && lease.SiteId == site && lease.ProtectedDirs is { Count: 1 }, "lease missing");
            var leased = lease!.ProtectedDirs![0];
            Check(leased.Path == "Members/Private" && leased.Realm == ProtectedDirectoryPolicy.DefaultRealm && leased.Users.Count == 1 && leased.Users[0].LoginName == "Bob" &&
                  ProtectedDirectoryHash.Verify("New-Secret-4567", leased.Users[0].PasswordHash), "lease content wrong");
            var other2 = await services.ListProtectedDirsAsync(admin, adminSession, tenant, site);
            Check(other2 is { Dirs.Count: 1 } && other2.Dirs[0].Users.Single().LoginName == "Bob" && other2.SyncState == "leased", "list or sync state wrong " + other2?.SyncState);
            Check(!System.Text.Json.JsonSerializer.Serialize(other2).Contains("pbkdf2", StringComparison.Ordinal), "list leaks hashes");
            Check(await Finish(lease), "complete failed");
            Check((await services.ListProtectedDirsAsync(admin, adminSession, tenant, site))!.SyncState == "succeeded", "sync state not succeeded");

            // --- Edits ride on one queued sync; removal of the last user keeps the directory protected (empty user list), removal of the directory empties the lease.
            Check(await services.UpdateProtectedDirAsync(admin, adminSession, tenant, site, dir.DirId, "Members only") == AccountStateResult.Success, "realm update failed");
            Check(await services.DeleteProtectedDirUserAsync(admin, adminSession, tenant, site, dir.DirId, bob.UserId) == AccountStateResult.Success, "user removal failed");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_operations WHERE site_id=@s AND operation_kind='syncDirAuth' AND state='queued'", ("@s", D(site))) == "1", "changes did not coalesce");
            var lease2 = await Claim();
            Check(lease2 is { ProtectedDirs: { Count: 1 } } && lease2.ProtectedDirs[0].Realm == "Members only" && lease2.ProtectedDirs[0].Users.Count == 0, "directory without users must stay in the lease");
            Check(await Finish(lease2!), "complete 2 failed");
            Check(await services.DeleteProtectedDirAsync(admin, adminSession, tenant, site, dir.DirId) == AccountStateResult.Success, "directory removal failed");
            var lease3 = await Claim();
            Check(lease3 is { ProtectedDirs.Count: 0 } && lease3.Kind == "syncDirAuth", "empty lease expected after removing every directory");
            Check(await Finish(lease3!), "complete 3 failed");
            Check(await services.DeleteProtectedDirAsync(admin, adminSession, tenant, site, dir.DirId) == AccountStateResult.NotFound, "second removal not NotFound");

            // --- Limits.
            for (var i = 0; i < ProtectedDirectoryPolicy.MaxDirsPerSite; i++)
                Check((await services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "d" + i, null)).Result == AccountStateResult.Success, "dir " + i);
            Check((await services.CreateProtectedDirAsync(admin, adminSession, tenant, site, "toomany", null)).Result == AccountStateResult.Conflict, "directory limit not enforced");
            var view = (await services.ListProtectedDirsAsync(admin, adminSession, tenant, site))!;
            var first = view.Dirs[0].DirId;
            for (var i = 0; i < ProtectedDirectoryPolicy.MaxUsersPerDir; i++)
                Check((await services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, first, "user" + i, "Long-Enough-Pass-" + i)).Result == AccountStateResult.Success, "user " + i);
            Check((await services.SetProtectedDirUserAsync(admin, adminSession, tenant, site, first, "onetoomany", "Long-Enough-Pass-x")).Result == AccountStateResult.Conflict, "user limit not enforced");

            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name LIKE 'protecteddir.%' AND actor_id=@a", ("@a", D(admin))) is { } audits && long.Parse(audits) >= 8, "audit events missing");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name LIKE 'protecteddir.%' AND (target_id LIKE '%Secret%' OR target_id LIKE '%pbkdf2%')") == "0", "audit leaked a secret");
            Console.WriteLine("PASS password-protected directories: validation, HTTPS precondition, isolation, hashed storage, Agent lease, coalescing, limits, audit");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@p WHERE server_id='server-a'", ("@p", previousPin));
        }
    }
}
