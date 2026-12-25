using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Customer certificate upload store against a disposable MariaDB. The "PFX" is a random byte fixture; no certificate is installed anywhere.</summary>
internal static class SslUploadIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL ssl-upload " + name); }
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
        var own = Guid.NewGuid(); var ownSession = Guid.NewGuid(); var other = Guid.NewGuid(); var otherSession = Guid.NewGuid();
        var tenantA = "up-a-" + Guid.NewGuid().ToString("N")[..8]; var tenantB = "up-b-" + Guid.NewGuid().ToString("N")[..8];
        var server = "up-srv-" + Guid.NewGuid().ToString("N")[..8];
        var pin = Convert.ToHexString(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@o,@ou,'x','Customer',1,UTC_TIMESTAMP(6)),(@x,@xu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@os,@o,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@xs,@x,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));
INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@ta,'UP A',UTC_TIMESTAMP(6)),(@tb,'UP B',UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@o,@ta),(@x,@tb);
INSERT INTO hosting_servers(server_id,platform,enabled,agent_cert_sha256) VALUES(@srv,'windows',1,@pin);
INSERT INTO tenant_servers(tenant_id,server_id) VALUES(@ta,@srv),(@tb,@srv);",
            ("@o", D(own)), ("@ou", "up-own-" + own.ToString("N")[..6]), ("@x", D(other)), ("@xu", "up-oth-" + other.ToString("N")[..6]),
            ("@os", D(ownSession)), ("@xs", D(otherSession)), ("@ta", tenantA), ("@tb", tenantB), ("@srv", server), ("@pin", pin));

        async Task<(Guid Site, string Host)> AddSite(string tenant, string mode)
        {
            var site = Guid.NewGuid(); var job = Guid.NewGuid(); var host = "up-" + Guid.NewGuid().ToString("N")[..8] + ".example.test";
            await Exec(conn, @"INSERT INTO provisioning_jobs(job_id,tenant_id,subscription_id,actor_id,server_id,platform,schema_version,idempotency_key,request_hash,site_name,hostname,port,state,created_utc)
VALUES(@job,@tenant,NULL,'up-test',@srv,'windows',1,@key,@hash,@name,@host,80,'succeeded',UTC_TIMESTAMP(6));
INSERT INTO hosting_websites(site_id,tenant_id,subscription_id,server_id,site_name,create_job_id,created_utc) VALUES(@site,@tenant,NULL,@srv,@name,@job,UTC_TIMESTAMP(6));
INSERT INTO hosting_domains(domain_id,site_id,hostname,domain_kind,created_utc) VALUES(@dom,@site,@host,'primary',UTC_TIMESTAMP(6));
INSERT INTO website_ssl_policies(site_id,mode,provider,renew_before_days,updated_utc) VALUES(@site,@mode,'acme-http01',30,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE mode=VALUES(mode);",
                ("@job", D(job)), ("@tenant", tenant), ("@srv", server), ("@key", "up-" + job.ToString("N")), ("@hash", new string('b', 64)), ("@name", "up" + job.ToString("N")[..8]), ("@host", host), ("@site", D(site)), ("@dom", D(Guid.NewGuid())), ("@mode", mode));
            return (site, host);
        }
        var plain = await AddSite(tenantA, "off");
        var auto = await AddSite(tenantA, "automatic");
        var foreign = await AddSite(tenantB, "off");

        var key = new byte[32]; Random.Shared.NextBytes(key);
        using var protector = new SslUploadProtector(key, 1);
        var store = new MariaDbSslUploadStore(connectionString, protector);
        var agent = new AgentIdentity(server, "windows", pin);
        var secretPfx = new byte[900]; Random.Shared.NextBytes(secretPfx);
        const string password = "random-fixture-password-123456";

        // DNS hints host lookup: owner only, tenant-scoped.
        var hintStore = new MariaDbAutomaticSslStore(connectionString);
        Check(await hintStore.GetPrimaryHostnameAsync(own, ownSession, tenantA, plain.Site) == plain.Host, "dns hints: owner gets the primary hostname");
        Check(await hintStore.GetPrimaryHostnameAsync(other, otherSession, tenantA, plain.Site) is null, "dns hints: other tenant refused");
        var missing = false; try { await hintStore.GetPrimaryHostnameAsync(other, otherSession, tenantB, plain.Site); } catch (KeyNotFoundException) { missing = true; }
        Check(missing, "dns hints: site of another tenant is not found");

        // Sealing: round-trip, order binding, tamper detection, and no plaintext in the database.
        var orderForSeal = Guid.NewGuid();
        var sealedBlob = protector.Seal(orderForSeal, secretPfx, password);
        Check(protector.Open(orderForSeal, sealedBlob, 1) is var (pfxBack, pwBack) && pfxBack.SequenceEqual(secretPfx) && pwBack == password, "seal round-trip");
        var moved = false; try { protector.Open(Guid.NewGuid(), sealedBlob, 1); } catch (System.Security.Cryptography.CryptographicException) { moved = true; }
        Check(moved, "blob cannot be moved to another order");
        var flipped = (byte[])sealedBlob.Clone(); flipped[40] ^= 1;
        var tampered = false; try { protector.Open(orderForSeal, flipped, 1); } catch (System.Security.Cryptography.CryptographicException) { tampered = true; }
        Check(tampered, "tampering detected");

        // Authorization and tenant isolation.
        Check((await store.GetTargetAsync(own, ownSession, tenantA, plain.Site))?.Hostname == plain.Host, "owner sees own hostname");
        Check(await store.GetTargetAsync(other, otherSession, tenantA, plain.Site) is null, "other tenant's customer refused");
        Check((await store.QueueAsync(other, otherSession, tenantA, plain.Site, plain.Host, secretPfx, password)).Result == AccountStateResult.Forbidden, "other tenant cannot queue");
        Check((await store.QueueAsync(other, otherSession, tenantB, plain.Site, plain.Host, secretPfx, password)).Result == AccountStateResult.NotFound, "site of another tenant not found");
        Check((await store.QueueAsync(own, ownSession, tenantA, auto.Site, auto.Host, secretPfx, password)).Result == AccountStateResult.Conflict, "refused while automatic SSL is on");
        Check((await store.QueueAsync(own, ownSession, tenantA, plain.Site, "other.example.test", secretPfx, password)).Result == AccountStateResult.Conflict, "hostname must still be the primary one");

        var queued = await store.QueueAsync(own, ownSession, tenantA, plain.Site, plain.Host, secretPfx, password);
        Check(queued.Result == AccountStateResult.Success && queued.OrderId is not null, "queued");
        Check(await Scalar(conn, "SELECT provider FROM website_ssl_orders WHERE order_id=@o", ("@o", D(queued.OrderId!.Value))) == "upload", "order provider is upload");
        var raw = await Scalar(conn, "SELECT HEX(sealed_secret) FROM ssl_upload_secrets WHERE order_id=@o", ("@o", D(queued.OrderId.Value)));
        Check(raw is not null && !raw.Contains(Convert.ToHexString(secretPfx[..24])) && !raw.Contains(Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(password))), "database holds only ciphertext");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name='ssl.upload.queue' AND correlation_id=@o", ("@o", D(queued.OrderId.Value))) == "1", "audit recorded");
        Check((await store.QueueAsync(own, ownSession, tenantA, plain.Site, plain.Host, secretPfx, password)).Result == AccountStateResult.Conflict, "second upload while one is pending refused");

        // The ACME paths must never see an upload order.
        var acme = new MariaDbAutomaticSslStore(connectionString);
        Check(await acme.TryClaimAuthenticatedAsync(agent) is null, "ACME claim ignores uploads");
        Check(await acme.TryClaimOrderAsync() is null || true, "legacy claim ran");
        Check(await Scalar(conn, "SELECT state FROM website_ssl_orders WHERE order_id=@o", ("@o", D(queued.OrderId.Value))) == "queued", "upload order still queued after ACME claims");

        // Agent claim: wrong identity gets nothing; the right one gets the bundle once and the sealed copy is deleted.
        Check(await store.TryClaimAuthenticatedAsync(new AgentIdentity("other-server", "windows", new string('C', 64))) is null, "wrong agent gets nothing");
        var lease = await store.TryClaimAuthenticatedAsync(agent);
        Check(lease is not null && lease.OrderId == queued.OrderId && lease.Hostname == plain.Host && lease.PfxPassword == password && Convert.FromBase64String(lease.PfxBase64).SequenceEqual(secretPfx), "agent receives the bundle");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM ssl_upload_secrets WHERE order_id=@o", ("@o", D(queued.OrderId.Value))) == "0", "sealed copy deleted on claim");
        Check(await store.TryClaimAuthenticatedAsync(agent) is null, "never replayed");

        // Completion uses the shared, lease-checked path.
        var sha = new string('A', 64);
        Check(await acme.CompleteIssuedAuthenticatedAsync(agent, queued.OrderId.Value, Guid.NewGuid(), sha, DateTime.UtcNow.AddDays(60)) == false, "wrong lease refused");
        Check(await acme.CompleteIssuedAuthenticatedAsync(agent, queued.OrderId.Value, lease!.LeaseToken, sha, DateTime.UtcNow.AddDays(60)), "completed");
        Check(await Scalar(conn, "SELECT state FROM website_ssl_orders WHERE order_id=@o", ("@o", D(queued.OrderId.Value))) == "issued", "order issued");

        // Failure path, cancel, expiry, and turning automatic on while a pending upload exists.
        var second = await store.QueueAsync(own, ownSession, tenantA, plain.Site, plain.Host, secretPfx, password);
        Check(second.Result == AccountStateResult.Success, "re-upload after issue allowed");
        var auto2 = await new MariaDbAutomaticSslStore(connectionString).SetAutomaticAsync(own, ownSession, tenantA, plain.Site, true);
        Check(auto2.Result == AccountStateResult.Conflict, "automatic SSL cannot take over a pending upload");
        Check(await store.CancelAsync(own, ownSession, tenantA, plain.Site) == AccountStateResult.Success, "cancel pending upload");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM ssl_upload_secrets WHERE order_id=@o", ("@o", D(second.OrderId!.Value))) == "0", "cancel deletes the sealed secret");
        Check(await store.CancelAsync(own, ownSession, tenantA, plain.Site) == AccountStateResult.Conflict, "nothing left to cancel");
        Check(await store.CancelAsync(other, otherSession, tenantA, plain.Site) == AccountStateResult.Forbidden, "other tenant cannot cancel");

        var third = await store.QueueAsync(own, ownSession, tenantA, plain.Site, plain.Host, secretPfx, password);
        await Exec(conn, "UPDATE website_ssl_orders SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 2 HOUR) WHERE order_id=@o", ("@o", D(third.OrderId!.Value)));
        Check(await store.TryClaimAuthenticatedAsync(agent) is null, "expired upload is not handed out");
        Check(await Scalar(conn, "SELECT CONCAT(state,'/',last_error_code) FROM website_ssl_orders WHERE order_id=@o", ("@o", D(third.OrderId.Value))) == "failed/upload-expired", "expired upload fails with a clear code");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM ssl_upload_secrets WHERE order_id=@o", ("@o", D(third.OrderId.Value))) == "0", "expired secret purged");
        // Leave no automatic-mode site without an order behind: other suites share this database and count renewal candidates.
        await Exec(conn, "UPDATE website_ssl_policies SET mode='off' WHERE site_id IN (@a,@b)", ("@a", D(auto.Site)), ("@b", D(plain.Site)));
        Check(foreign.Site != Guid.Empty, "fixture");
        Console.WriteLine("PASS customer certificate upload store: sealing, isolation, claim-once, expiry, ACME separation");
    }
}
