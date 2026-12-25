using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

// "Log in as" over HTTP against the real API process: step-up, restricted routes, audit trail, stop and sign-out.
internal static class LoginAsHttp
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception("login-as http: " + message); }

    internal static async Task RunAsync(HttpClient api, string db, MariaDbAccountStore accounts, byte[] mfaKey, string nonce, string password)
    {
        using var protector = new TotpSecretProtector(mfaKey, 1);
        await using var conn = MariaDbConnections.Create(db);
        await conn.OpenAsync();
        async Task Sql(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<long> Count(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new("Bearer", token);
            if (body is not null) request.Content = JsonContent.Create(body);
            return await api.SendAsync(request);
        }
        string Code(byte[] secret, int offset = 0) => TotpAuthenticator.GenerateCode(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset);

        var adminName = "la-admin-" + nonce[..12]; var customerName = "la-cust-" + nonce[..12]; var peerName = "la-peer-" + nonce[..12];
        var admin = await accounts.CreateAsync(adminName, password, PanelRole.Admin, "http-tests");
        var peerAdmin = await accounts.CreateAsync(peerName, password, PanelRole.Admin, "http-tests");
        var customer = await accounts.CreateAsync(customerName, password, PanelRole.Customer, "http-tests");
        var secret = TotpAuthenticator.CreateSecret();
        await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@a,@s,1,1,-1,UTC_TIMESTAMP(6))", ("@a", admin.ToString("D")), ("@s", protector.Protect(admin, secret)));
        var tenantA = "la-a-" + nonce[..12]; var tenantB = "la-b-" + nonce[..12];
        foreach (var t in new[] { tenantA, tenantB }) await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Login-as HTTP',UTC_TIMESTAMP(6))", ("@t", t));
        await Sql("INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", ("@a", customer.ToString("D")), ("@t", tenantA));

        // The administrator signs in with a code; the same code can never be used again for the step-up.
        var loginCode = Code(secret);
        // Sign-in has a shared 5 per minute limit; earlier tests in this process may have used it up.
        async Task<string> Login(object body)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var login = await api.PostAsJsonAsync("/api/v1/auth/login", body);
                if (login.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(TimeSpan.FromSeconds(31)); continue; }
                Check(login.IsSuccessStatusCode, "login failed: " + login.StatusCode);
                using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
                return json.RootElement.GetProperty("accessToken").GetString()!;
            }
            throw new Exception("login-as http: login stayed rate limited");
        }
        var adminToken = await Login(new { username = adminName, password, totpCode = loginCode });
        var customerToken = await Login(new { username = customerName, password });
        async Task<HttpStatusCode> Start(string token, Guid target, string? code)
        {
            using var response = await Send(HttpMethod.Post, LoginAsPolicy.StartPath, token, new { targetAccountId = target, totpCode = code });
            return response.StatusCode;
        }
        Check(await Start(customerToken, customer, "000000") == HttpStatusCode.Forbidden, "a customer started login-as");
        Check(await Start("not-a-token", customer, "000000") == HttpStatusCode.Unauthorized, "an invalid token started login-as");
        Check(await Start(adminToken, peerAdmin, Code(secret, 1)) == HttpStatusCode.Forbidden, "an administrator was impersonated");
        Check(await Start(adminToken, admin, Code(secret, 1)) == HttpStatusCode.Forbidden, "self impersonation allowed");
        Check(await Start(adminToken, Guid.NewGuid(), Code(secret, 1)) == HttpStatusCode.Forbidden, "unknown target accepted");
        Check(await Start(adminToken, customer, null) == HttpStatusCode.Forbidden, "start without a code accepted");
        Check(await Start(adminToken, customer, "000000") == HttpStatusCode.Forbidden, "start with a wrong code accepted");
        Check(await Start(adminToken, customer, loginCode) == HttpStatusCode.Forbidden, "the sign-in code was reused for the step-up");
        Check(await Count("SELECT COUNT(*) FROM panel_sessions WHERE impersonator_account_id=@a", ("@a", admin.ToString("D"))) == 0, "a refused start created a session");

        var stepUp = Code(secret, 1);
        string impToken;
        using (var start = await Send(HttpMethod.Post, LoginAsPolicy.StartPath, adminToken, new { targetAccountId = customer, totpCode = stepUp }))
        {
            Check(start.StatusCode == HttpStatusCode.OK, "valid start refused: " + start.StatusCode);
            using var json = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var session = json.RootElement.GetProperty("session");
            impToken = session.GetProperty("accessToken").GetString()!;
            Check(session.GetProperty("expiresIn").GetInt32() is > 25 * 60 and <= 30 * 60, "impersonation is not about 30 minutes");
            Check(session.GetProperty("maxExpiresUtc").GetDateTime() == session.GetProperty("expiresUtc").GetDateTime(), "impersonation can be extended");
            Check(json.RootElement.GetProperty("target").GetProperty("username").GetString() == customerName && json.RootElement.GetProperty("administrator").GetProperty("username").GetString() == adminName, "start did not describe both identities");
        }
        // Replaying the step-up code for another start fails.
        Check(await Start(adminToken, customer, stepUp) == HttpStatusCode.Forbidden, "the step-up code was replayed");

        // The impersonation session sees exactly what the customer sees.
        using (var me = await Send(HttpMethod.Get, "/api/v1/auth/me", impToken))
        using (var plain = await Send(HttpMethod.Get, "/api/v1/auth/me", customerToken))
        {
            Check(me.StatusCode == HttpStatusCode.OK, "me refused");
            using var a = JsonDocument.Parse(await me.Content.ReadAsStringAsync());
            using var b = JsonDocument.Parse(await plain.Content.ReadAsStringAsync());
            Check(a.RootElement.GetProperty("id").GetString() == customer.ToString("D") && a.RootElement.GetProperty("role").GetString() == "Customer", "me does not show the customer");
            Check(a.RootElement.GetProperty("tenants").ToString() == b.RootElement.GetProperty("tenants").ToString() && a.RootElement.GetProperty("tenants").GetArrayLength() == 1, "tenant list differs from the customer's");
        }
        using (var ownCustomer = await Send(HttpMethod.Get, $"/api/v1/tenants/{tenantA}/subscriptions", customerToken))
        using (var ownImpersonation = await Send(HttpMethod.Get, $"/api/v1/tenants/{tenantA}/subscriptions", impToken))
            Check(ownCustomer.StatusCode == HttpStatusCode.OK && ownImpersonation.StatusCode == HttpStatusCode.OK, "the customer's own tenant is not visible through login-as");
        foreach (var url in new[] { "/api/v1/admin/servers/fleet", "/api/v1/admin/audit", $"/api/v1/tenants/{tenantB}/subscriptions" })
        {
            using var asCustomer = await Send(HttpMethod.Get, url, customerToken);
            using var asImpersonation = await Send(HttpMethod.Get, url, impToken);
            Check(asImpersonation.StatusCode == asCustomer.StatusCode && asImpersonation.StatusCode != HttpStatusCode.OK, "isolation differs from the customer for " + url);
        }

        // Credential and key routes are refused for the whole session.
        foreach (var (method, url) in new[] {
            (HttpMethod.Post, "/api/v1/auth/mfa/begin"), (HttpMethod.Post, "/api/v1/auth/mfa/confirm"), (HttpMethod.Post, "/api/v1/auth/reset-password"),
            (HttpMethod.Post, "/api/v1/auth/session/extend"), (HttpMethod.Get, "/api/v1/auth/devices"), (HttpMethod.Get, "/api/v1/auth/sessions"),
            (HttpMethod.Post, "/api/v1/auth/logout"), (HttpMethod.Post, LoginAsPolicy.StartPath), (HttpMethod.Post, "/api/v1/admin/accounts"),
            (HttpMethod.Put, $"/api/v1/admin/accounts/{customer:D}/role"), (HttpMethod.Post, "/api/v1/admin/partner-clients") })
        {
            using var response = await Send(method, url, impToken, new { });
            Check(response.StatusCode == HttpStatusCode.Forbidden && (await response.Content.ReadAsStringAsync()).Contains(LoginAsPolicy.BlockedCode), $"{method} {url} was not refused");
        }
        Check(await Count("SELECT COUNT(*) FROM panel_sessions WHERE account_id=@a AND impersonator_session_id IS NULL", ("@a", customer.ToString("D"))) == 1, "a normal session was created for the customer");

        // A state-changing request is audited with both identities, whatever its outcome.
        using (var write = await Send(HttpMethod.Post, "/api/v1/admin/subscriptions/remove", impToken, new { subscriptionIds = new[] { Guid.NewGuid() }, confirm = true }))
            Check(write.StatusCode != HttpStatusCode.OK, "a customer removed subscriptions");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='loginas.POST /api/v1/admin/subscriptions/remove' AND actor_id=@a AND target_id=@c AND outcome IN ('denied','failure')", ("@a", admin.ToString("D")), ("@c", customer.ToString("D"))) == 1, "write not audited with both identities");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='loginas.POST /api/v1/auth/mfa/begin' AND actor_id=@a AND target_id=@c AND outcome='denied'", ("@a", admin.ToString("D")), ("@c", customer.ToString("D"))) == 1, "refused route not audited");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='loginas.start' AND actor_id=@a AND target_id=@c AND outcome='success'", ("@a", admin.ToString("D")), ("@c", customer.ToString("D"))) == 1, "start not audited");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='loginas.start' AND actor_id=@a AND outcome='denied'", ("@a", admin.ToString("D"))) >= 5, "refused starts not audited");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name LIKE 'loginas.GET %' AND outcome<>'denied' AND actor_id=@a", ("@a", admin.ToString("D"))) == 0, "reads were audited");

        // "Thoát": only the impersonation ends; the administrator stays signed in.
        using (var stop = await Send(HttpMethod.Post, LoginAsPolicy.StopPath, impToken))
            Check(stop.StatusCode == HttpStatusCode.NoContent, "stop failed");
        using (var after = await Send(HttpMethod.Get, "/api/v1/auth/me", impToken))
            Check(after.StatusCode == HttpStatusCode.Unauthorized, "session survived stop");
        using (var still = await Send(HttpMethod.Get, "/api/v1/auth/me", adminToken))
            Check(still.StatusCode == HttpStatusCode.OK, "stop ended the administrator session");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='loginas.stop' AND actor_id=@a AND target_id=@c AND outcome='success'", ("@a", admin.ToString("D")), ("@c", customer.ToString("D"))) == 1, "stop not audited");
        using (var stopAdmin = await Send(HttpMethod.Post, LoginAsPolicy.StopPath, adminToken))
            Check(stopAdmin.StatusCode == HttpStatusCode.Unauthorized, "stop accepted for a normal session");
        Console.WriteLine("PASS login-as over HTTP: step-up, refused credential routes, tenant isolation, audit with both identities, stop");
    }
}
