using System.Security.Cryptography;
using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Database users against a disposable MariaDB: validation, tenant isolation, queued Agent operations, one-time password, grants, removal, lease recovery, audit.</summary>
internal static class DatabaseUsersIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL database users " + name); }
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
        Check(!MariaDbDatabaseUserStore.Enabled, "flag is off by default");
        using var protector = new DatabaseSecretProtector(RandomNumberGenerator.GetBytes(32), 1);
        var store = new MariaDbDatabaseUserStore(connectionString, protector);
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        var agent = new AgentIdentity("server-a", "windows", pin);
        var wrongAgent = new AgentIdentity("server-a", "windows", new string('B', 64));
        var tenant = "du-t-" + Guid.NewGuid().ToString("N")[..8]; var other = "du-o-" + Guid.NewGuid().ToString("N")[..8];
        var admin = Guid.NewGuid(); var adminSession = Guid.NewGuid(); var cust = Guid.NewGuid(); var custSession = Guid.NewGuid();
        var previousPin = await Scalar(conn, "SELECT agent_cert_sha256 FROM hosting_servers WHERE server_id='server-a'");
        try
        {
            await Exec(conn, @"UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a';
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Du',UTC_TIMESTAMP(6)),(@o,'Other',UTC_TIMESTAMP(6));
INSERT IGNORE INTO tenant_servers(tenant_id,server_id) VALUES(@t,'server-a'),(@o,'server-a');
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Admin',1,UTC_TIMESTAMP(6)),(@c,@cu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,@o);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO server_database_catalog(server_id,engine,engine_version,enabled,updated_utc) VALUES('server-a','mariadb','11',1,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE enabled=1;",
                ("@pin", pin), ("@t", tenant), ("@o", other), ("@a", D(admin)), ("@au", "du-admin-" + admin.ToString("N")[..8]), ("@c", D(cust)), ("@cu", "du-cust-" + cust.ToString("N")[..8]),
                ("@as", D(adminSession)), ("@cs", D(custSession)));

            async Task<Guid> AddSite(string tenantId)
            {
                var site = Guid.NewGuid(); var job = Guid.NewGuid();
                await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,NULL,'du-test','server-a','windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,NULL,'server-a',@name,@job,UTC_TIMESTAMP(6));",
                    ("@job", D(job)), ("@tenant", tenantId), ("@key", "du-" + job.ToString("N")), ("@hash", new string('a', 64)), ("@name", "d" + job.ToString("N")[..10]), ("@host", "d" + job.ToString("N")[..8] + ".example.test"), ("@site", D(site)));
                return site;
            }
            async Task<Guid> AddDatabase(Guid site, string engine, string state)
            {
                var id = Guid.NewGuid();
                await Exec(conn, @"INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc)
VALUES(@id,@site,'server-a',@engine,@db,@login,256,@state,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))",
                    ("@id", D(id)), ("@site", D(site)), ("@engine", engine), ("@db", DatabaseUserPolicy.DatabaseNameFor(id)), ("@login", "escu_" + id.ToString("N")), ("@state", state));
                return id;
            }
            var site = await AddSite(tenant); var otherSite = await AddSite(other);
            var db1 = await AddDatabase(site, "mariadb", "ready"); var db2 = await AddDatabase(site, "mariadb", "ready");
            var dbMysql = await AddDatabase(site, "mysql", "ready"); var dbQueued = await AddDatabase(site, "mariadb", "queued"); var dbOther = await AddDatabase(otherSite, "mariadb", "ready");
            DatabaseUserGrantRequest G(Guid id, string access = "full") => new(id, access);
            // The Agent claims the oldest operation of the server; operations of other test users are failed and skipped.
            async Task<DatabaseUserOperationLease?> ClaimFor(Guid userId)
            {
                for (var i = 0; i < 6; i++)
                {
                    var next = await store.TryClaimAuthenticatedAsync(agent);
                    if (next is null || next.UserId == userId) return next;
                    await store.CompleteAuthenticatedAsync(agent, next.OperationId, next.LeaseToken, false, "skipped");
                }
                return null;
            }

            // Input is validated before anything is stored.
            foreach (var bad in new[] { "ab", "1abc", "has space", "root", "x'; DROP", new string('a', 33) })
                Check(await Throws<ArgumentException>(() => store.CreateAsync(admin, adminSession, tenant, site, bad, "mariadb", [G(db1)])), "label refused " + bad);
            Check(await Throws<ArgumentException>(() => store.CreateAsync(admin, adminSession, tenant, site, "okname", "oracle", [G(db1)])), "engine refused");
            Check(await Throws<ArgumentException>(() => store.CreateAsync(admin, adminSession, tenant, site, "okname", "mariadb", [new(db1, "owner")])), "access refused");
            Check(await Throws<ArgumentException>(() => store.CreateAsync(admin, adminSession, tenant, site, "okname", "mariadb", [G(db1), G(db1, "read")])), "duplicate database refused");

            // Tenant isolation: a customer of another tenant can neither list, create nor reveal.
            Check((await store.CreateAsync(cust, custSession, tenant, site, "intruder", "mariadb", [G(db1)])).Result == AccountStateResult.Forbidden, "other tenant cannot create");
            Check(await store.ListAsync(cust, custSession, tenant, site) is null, "other tenant cannot list");
            Check(await Throws<KeyNotFoundException>(() => store.ListAsync(admin, adminSession, tenant, Guid.NewGuid())), "unknown site");
            // Databases of another website, another engine or not ready are refused.
            foreach (var (name, db) in new[] { ("foreign", dbOther), ("engine", dbMysql), ("queued", dbQueued) })
                Check((await store.CreateAsync(admin, adminSession, tenant, site, "u_" + name, "mariadb", [G(db)])).Result == AccountStateResult.Conflict, "grant refused: " + name);
            Check((await store.CreateAsync(admin, adminSession, tenant, site, "nocat", "sqlserver", [])).Result == AccountStateResult.Conflict, "engine not enabled on the server");

            var created = await store.CreateAsync(admin, adminSession, tenant, site, "app_web", "mariadb", [G(db1), G(db2, "read")]);
            Check(created.Result == AccountStateResult.Success && created.UserId != Guid.Empty, "create");
            Check((await store.CreateAsync(admin, adminSession, tenant, site, "APP_WEB", "mariadb", [])).Result == AccountStateResult.Conflict, "label unique per site, case-insensitive");
            Check((await store.CreateAsync(admin, adminSession, other, otherSite, "app_web", "mariadb", [G(dbOther)])).Result == AccountStateResult.Success, "same label allowed on another website");
            var listed = (await store.ListAsync(admin, adminSession, tenant, site))!;
            Check(listed.Count == 1 && listed[0].LoginName == DatabaseUserPolicy.LoginFor(created.UserId) && listed[0].State == "queued" && listed[0].PendingOperation == "create" && listed[0].Grants.Count == 2, "list shows queued create");
            Check(!listed[0].PasswordAvailable, "no password before the Agent finishes");
            Check((await store.ResetPasswordAsync(admin, adminSession, tenant, site, created.UserId)).Result == AccountStateResult.Conflict, "no second operation while one is active");
            Check((await store.RemoveAsync(admin, adminSession, tenant, site, created.UserId)).Result == AccountStateResult.Conflict, "no removal while one is active");

            // Agent: only the pinned server claims; the lease carries the derived names.
            Check(await store.TryClaimAuthenticatedAsync(wrongAgent) is null, "unpinned Agent claims nothing");
            var lease = await ClaimFor(created.UserId);
            Check(lease is not null && lease.UserId == created.UserId && lease.Kind == "create" && lease.Engine == "mariadb" && lease.LoginName == DatabaseUserPolicy.LoginFor(created.UserId), "claim create");
            Check(lease!.Grants.Count == 2 && lease.Grants.All(g => g.DatabaseName == DatabaseUserPolicy.DatabaseNameFor(g.DatabaseId)) && lease.Grants.Any(g => g.DatabaseId == db2 && g.Access == "read"), "lease grants");
            Check(await ClaimFor(created.UserId) is null, "leased operation is not claimed twice");
            Check(!await store.StoreGeneratedPasswordAuthenticatedAsync(agent, lease.OperationId, Guid.NewGuid(), created.UserId, "Abcdefghijklmnop1234!", default), "wrong lease token refused");
            Check(!await store.StoreGeneratedPasswordAuthenticatedAsync(wrongAgent, lease.OperationId, lease.LeaseToken, created.UserId, "Abcdefghijklmnop1234!", default), "wrong Agent refused");
            Check(!await store.StoreGeneratedPasswordAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, created.UserId, "short", default), "short password refused");
            // Completing without a password must not report success for a create.
            Check(await store.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, null), "complete without password answers");
            var broken = (await store.ListAsync(admin, adminSession, tenant, site))![0];
            Check(broken.State == "needsAttention" && broken.LastError == "credential_missing" && !broken.PasswordIssued, "create without a password needs attention");

            // Repair through a password reset: the Agent stores the password, then completes.
            var repair = await store.ResetPasswordAsync(admin, adminSession, tenant, site, created.UserId);
            Check(repair.Result == AccountStateResult.Success, "reset allowed after a failed create");
            lease = await ClaimFor(created.UserId);
            Check(lease is not null && lease.Kind == "password", "claim password reset");
            const string secret = "Zk9!pQ2#vN7@xL4$wR8&mT3^";
            Check(await store.StoreGeneratedPasswordAuthenticatedAsync(agent, lease!.OperationId, lease.LeaseToken, created.UserId, secret, default), "password stored");
            Check(await store.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, null), "complete reset");
            Check(!await store.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, null), "a finished lease cannot be completed twice");
            var ready = (await store.ListAsync(admin, adminSession, tenant, site))![0];
            Check(ready.State == "ready" && ready.PasswordAvailable && ready.PasswordIssued && ready.LastError is null && ready.PendingOperation is null, "ready with a password to reveal");
            Check((await store.RevealPasswordOnceAsync(cust, custSession, tenant, site, created.UserId)).Result == AccountStateResult.Forbidden, "other tenant cannot reveal");
            var revealed = await store.RevealPasswordOnceAsync(admin, adminSession, tenant, site, created.UserId);
            Check(revealed.Result == AccountStateResult.Success && revealed.Password == secret, "reveal returns the password");
            Check((await store.RevealPasswordOnceAsync(admin, adminSession, tenant, site, created.UserId)).Result == AccountStateResult.NotFound, "password shows only once");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='database.user.credential.reveal' AND target_id=@t AND occurred_utc>=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)", ("@t", D(created.UserId))) == "1", "reveal audited");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE target_id=@t AND action_name LIKE '%secret%'", ("@t", D(created.UserId))) == "0", "no password in audit");

            // Change which databases the user may use.
            Check((await store.SetGrantsAsync(admin, adminSession, tenant, site, created.UserId, [G(dbQueued)])).Result == AccountStateResult.Conflict, "grant to a database that is not ready refused");
            Check((await store.SetGrantsAsync(cust, custSession, tenant, site, created.UserId, [G(db1)])).Result == AccountStateResult.Forbidden, "other tenant cannot change grants");
            var sync = await store.SetGrantsAsync(admin, adminSession, tenant, site, created.UserId, [G(db2, "full")]);
            Check(sync.Result == AccountStateResult.Success, "set grants");
            var after = (await store.ListAsync(admin, adminSession, tenant, site))![0];
            Check(after.Grants.Count == 1 && after.Grants[0].DatabaseId == db2 && after.Grants[0].Access == "full" && after.PendingOperation == "sync", "grants replaced");
            lease = await ClaimFor(created.UserId);
            Check(lease is not null && lease.Kind == "sync" && lease.Grants.Count == 1, "claim sync with the desired grants");

            // A lease that ran out is claimed again, and the old lease token stops working.
            await Exec(conn, "UPDATE database_user_operations SET lease_until_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE operation_id=@op", ("@op", D(lease!.OperationId)));
            var second = await store.TryClaimAuthenticatedAsync(agent);
            Check(second is not null && second.OperationId == lease.OperationId && second.LeaseToken != lease.LeaseToken, "expired lease is claimed again");
            Check(!await store.CompleteAuthenticatedAsync(agent, lease.OperationId, lease.LeaseToken, true, null), "old lease token refused");
            Check(await store.CompleteAuthenticatedAsync(agent, second!.OperationId, second.LeaseToken, false, "mysql-failed"), "failure reported");
            var failed = (await store.ListAsync(admin, adminSession, tenant, site))![0];
            Check(failed.State == "ready" && failed.LastError == "mysql-failed", "failed sync keeps the user usable and shows the error");
            Check(!await store.CompleteAuthenticatedAsync(agent, Guid.NewGuid(), Guid.NewGuid(), true, "bad code!"), "malformed error code refused");

            // Remove: the row disappears only after the Agent confirms.
            var remove = await store.RemoveAsync(admin, adminSession, tenant, site, created.UserId);
            Check(remove.Result == AccountStateResult.Success, "remove requested");
            Check((await store.ListAsync(admin, adminSession, tenant, site))![0].State == "removing", "user shows as removing");
            Check((await store.SetGrantsAsync(admin, adminSession, tenant, site, created.UserId, [])).Result == AccountStateResult.Conflict, "no changes while removing");
            lease = await ClaimFor(created.UserId);
            Check(lease is not null && lease.Kind == "drop", "claim drop");
            Check(await store.CompleteAuthenticatedAsync(agent, lease!.OperationId, lease.LeaseToken, true, null), "drop completed");
            Check((await store.ListAsync(admin, adminSession, tenant, site))!.Count == 0, "user is gone");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM website_database_user_grants WHERE user_id=@u", ("@u", D(created.UserId))) == "0", "grants removed with the user");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='database.user.drop.completed' AND target_id=@t", ("@t", D(created.UserId))) == "1", "removal audited");
            Check(await Scalar(conn, "SELECT COUNT(*) FROM database_user_secrets WHERE user_id=@u", ("@u", D(created.UserId))) == "0", "secret removed with the user");
            Check((await store.RemoveAsync(admin, adminSession, tenant, site, created.UserId)).Result == AccountStateResult.NotFound, "removing twice is NotFound");
            // The label can be used again once the user is gone.
            Check((await store.CreateAsync(admin, adminSession, tenant, site, "app_web", "mariadb", [])).Result == AccountStateResult.Success, "label reusable after removal");
            Console.WriteLine("PASS database users: validation, tenant isolation, queued Agent operations, one-time password, grants, lease recovery, removal and audit");
        }
        finally
        {
            await Exec(conn, "UPDATE hosting_servers SET agent_cert_sha256=@p WHERE server_id='server-a'", ("@p", previousPin));
        }
    }
}
