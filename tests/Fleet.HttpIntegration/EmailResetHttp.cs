using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

// Password recovery over HTTP against the real API process: uniform forgot-password answer, administrator temporary
// password with step-up, forced change (restricted session), admin-only mail settings that never return the password.
internal static class EmailResetHttp
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception("email reset http: " + message); }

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
        // Shared fixed-window limits (5/min) are used up by earlier tests: wait for the next window instead of failing.
        async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> make)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var response = await api.SendAsync(make());
                if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(31));
            }
            throw new Exception("email reset http: stayed rate limited");
        }
        Func<HttpRequestMessage> Post(string url, object? body, string? token = null, HttpMethod? method = null) => () =>
        {
            var request = new HttpRequestMessage(method ?? HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            return request;
        };
        async Task<string> Login(string user, string pass, Func<string?>? totp, bool expectPending)
        {
            using var response = await Send(() => Post("/api/v1/auth/login", new { username = user, password = pass, totpCode = totp?.Invoke() })());
            Check(response.IsSuccessStatusCode, "login failed " + response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(json.RootElement.GetProperty("mustChangePassword").GetBoolean() == expectPending, "mustChangePassword flag wrong");
            return json.RootElement.GetProperty("accessToken").GetString()!;
        }

        var adminName = "er-admin-" + nonce[..12]; var userName = "er-user-" + nonce[..12];
        var admin = await accounts.CreateAsync(adminName, password, PanelRole.Admin, "http-tests");
        var user = await accounts.CreateAsync(userName, password, PanelRole.Customer, "http-tests");
        var secret = TotpAuthenticator.CreateSecret();
        await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@a,@s,1,1,-1,UTC_TIMESTAMP(6))", ("@a", admin.ToString("D")), ("@s", protector.Protect(admin, secret)));
        string Code(int offset) => TotpAuthenticator.GenerateCode(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset);

        // Same answer for a real account, an unknown name and an empty request: no enumeration.
        var answers = new List<string>();
        foreach (var identifier in new[] { userName, "nobody-" + nonce, "" })
        {
            using var r = await Send(Post("/api/v1/auth/forgot-password", new { identifier }));
            Check(r.StatusCode == HttpStatusCode.Accepted, "forgot-password status " + r.StatusCode);
            answers.Add(await r.Content.ReadAsStringAsync());
        }
        Check(answers.Distinct().Count() == 1, "forgot-password answers differ");

        var adminToken = await Login(adminName, password, () => Code(0), false);
        var userToken = await Login(userName, password, null, false);
        // Mail settings: administrators only, the stored password never comes back.
        using (var denied = await api.SendAsync(Post("/api/v1/admin/settings/email", null, userToken, HttpMethod.Get)())) Check(denied.StatusCode == HttpStatusCode.Forbidden, "customer read mail settings");
        using (var put = await Send(Post("/api/v1/admin/settings/email", new { host = "smtp.example.invalid", port = 587, tlsMode = "starttls", username = "mailer", password = "S3cret-http-smtp", fromAddress = "noreply@example.invalid", fromName = "ESC" }, adminToken, HttpMethod.Put)))
            Check(put.StatusCode == HttpStatusCode.NoContent, "admin could not save mail settings: " + put.StatusCode);
        using (var get = await api.SendAsync(Post("/api/v1/admin/settings/email", null, adminToken, HttpMethod.Get)()))
        {
            var text = await get.Content.ReadAsStringAsync();
            Check(get.IsSuccessStatusCode && !text.Contains("S3cret") && text.Contains("\"passwordSet\":true"), "mail settings view leaked or wrong: " + text);
        }
        using (var bad = await Send(Post("/api/v1/admin/settings/email", new { host = "smtp.example.invalid", port = 587, tlsMode = "none", username = "mailer", password = "x", fromAddress = "noreply@example.invalid" }, adminToken, HttpMethod.Put)))
            Check(bad.StatusCode == HttpStatusCode.BadRequest, "password over an unencrypted connection accepted");

        // Temporary password: wrong code refused, one valid code issues it.
        async Task<HttpResponseMessage> Issue(string? token, Func<string?> code) => await Send(() => Post("/api/v1/admin/accounts/" + user.ToString("D") + "/temporary-password", new { totpCode = code(), enableAccount = true }, token)());
        using (var wrong = await Issue(adminToken, () => "000000")) Check(wrong.StatusCode == HttpStatusCode.Forbidden, "temporary password issued without a valid code");
        using (var byCustomer = await Issue(userToken, () => Code(1))) Check(byCustomer.StatusCode == HttpStatusCode.Forbidden || byCustomer.StatusCode == HttpStatusCode.Unauthorized, "customer issued a temporary password");
        string temp;
        using (var ok = await Issue(adminToken, () => Code(1)))
        {
            Check(ok.IsSuccessStatusCode, "temporary password failed " + ok.StatusCode);
            using var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
            temp = json.RootElement.GetProperty("temporaryPassword").GetString()!;
        }
        using (var oldSession = await api.SendAsync(Post("/api/v1/auth/me", null, userToken, HttpMethod.Get)())) Check(oldSession.StatusCode == HttpStatusCode.Unauthorized, "old session survived");

        // Forced change: the pending session reaches only me, change-password, extend and logout.
        var pending = await Login(userName, temp, null, true);
        using (var me = await api.SendAsync(Post("/api/v1/auth/me", null, pending, HttpMethod.Get)()))
            Check(me.IsSuccessStatusCode && (await me.Content.ReadAsStringAsync()).Contains("\"mustChangePassword\":true"), "me does not report the pending change");
        using (var blocked = await api.SendAsync(Post("/api/v1/auth/sessions", null, pending, HttpMethod.Get)())) Check(blocked.StatusCode == HttpStatusCode.Unauthorized, "pending session reached a normal route");
        using (var weak = await Send(Post("/api/v1/auth/change-password", new { currentPassword = temp, newPassword = "short" }, pending))) Check(weak.StatusCode == HttpStatusCode.Unauthorized, "weak new password accepted");
        using (var changed = await Send(Post("/api/v1/auth/change-password", new { currentPassword = temp, newPassword = "http-new-password-9876" }, pending))) Check(changed.StatusCode == HttpStatusCode.NoContent, "change-password failed " + changed.StatusCode);
        using (var after = await api.SendAsync(Post("/api/v1/auth/sessions", null, pending, HttpMethod.Get)())) Check(after.IsSuccessStatusCode, "session still restricted after the change");
        using (var oldTemp = await Send(Post("/api/v1/auth/login", new { username = userName, password = temp }))) Check(oldTemp.StatusCode == HttpStatusCode.Unauthorized, "temporary password still works");
        await Login(userName, "http-new-password-9876", null, false);

        // Reset links: garbage tokens are refused identically and the check endpoint reveals nothing else.
        using (var check = await Send(Post("/api/v1/auth/reset-password/check", new { token = new string('a', 43) })))
            Check(check.IsSuccessStatusCode && (await check.Content.ReadAsStringAsync()).Contains("\"valid\":false"), "unknown token reported valid");
        using (var confirm = await Send(Post("/api/v1/auth/reset-password/confirm", new { token = new string('a', 43), newPassword = "another-password-1234" })))
            Check(confirm.StatusCode == HttpStatusCode.Unauthorized, "unknown token reset a password");
        Console.WriteLine("PASS HTTP password recovery: uniform forgot-password, mail settings admin-only without password echo, temporary password step-up and forced change");
    }
}
