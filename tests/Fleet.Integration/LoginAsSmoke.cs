using Esc.Panel.Core;
using Esc.Panel.Data;

// "Log in as customer/reseller" store rules against a disposable MariaDB: eligibility, step-up code, parent-session
// binding, no extension, no listing, tenant isolation and revocation.
internal static class LoginAsSmoke
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception("login-as: " + message); }

    internal static async Task RunAsync(string db, MariaDbAccountStore accounts)
    {
        var sessions = new MariaDbSessionStore(db);
        var impersonation = new MariaDbImpersonationStore(db);
        var principals = new MariaDbPrincipalStore(db);
        var tokens = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "login-as-test", "login-as-test");
        using var protector = new TotpSecretProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), 1);
        var totp = new MariaDbTotpStore(db, protector);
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
        async Task<(Guid Id, Guid Session, byte[] Secret)> NewUser(PanelRole role, bool mfa = false)
        {
            var id = await accounts.CreateAsync("la-" + Guid.NewGuid().ToString("N")[..20], "disposable-login-as-password-12345", role, "login-as-tests");
            var secret = TotpAuthenticator.CreateSecret();
            if (mfa) await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@a,@s,1,1,-1,UTC_TIMESTAMP(6))", ("@a", id.ToString("D")), ("@s", protector.Protect(id, secret)));
            var issued = tokens.IssueSession(id, TimeSpan.FromMinutes(10));
            Check(await sessions.CreateAsync(id, issued.SessionId, issued.ExpiresUtc), "session fixture failed");
            return (id, issued.SessionId, secret);
        }
        IssuedSession Impersonation(Guid target, Guid admin, int minutes = 30) => tokens.IssueSession(target, TimeSpan.FromMinutes(minutes), impersonatorId: admin);
        static string CodeFor(byte[] secret, int offset = 0) => TotpAuthenticator.GenerateCode(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset);

        // --- Step-up code ----------------------------------------------------------
        var (mfaAdmin, _, mfaSecret) = await NewUser(PanelRole.Admin, mfa: true);
        Check(!await totp.ConsumeStepUpAsync(mfaAdmin, "000000"), "wrong step-up code accepted");
        Check(!await totp.ConsumeStepUpAsync(mfaAdmin, null) && !await totp.ConsumeStepUpAsync(mfaAdmin, "12345") && !await totp.ConsumeStepUpAsync(mfaAdmin, "abcdef"), "malformed step-up code accepted");
        var good = CodeFor(mfaSecret);
        Check(await totp.ConsumeStepUpAsync(mfaAdmin, good), "valid step-up code refused");
        Check(!await totp.ConsumeStepUpAsync(mfaAdmin, good), "step-up code was replayed");
        Check(!await totp.ConsumeStepUpAsync(mfaAdmin, CodeFor(mfaSecret, -1)), "an older code was accepted after a newer one");
        var (noMfaAdmin, _, noMfaSecret) = await NewUser(PanelRole.Admin);
        Check(!await totp.ConsumeStepUpAsync(noMfaAdmin, CodeFor(noMfaSecret)), "step-up passed without MFA enrolment");
        var (otherAdmin, _, _) = await NewUser(PanelRole.Admin, mfa: true);
        Check(!await totp.ConsumeStepUpAsync(otherAdmin, CodeFor(mfaSecret, 1)), "another account's code accepted");

        // --- Start rules -------------------------------------------------------------
        var (admin, adminSession, _) = await NewUser(PanelRole.Admin);
        var (customer, _, _) = await NewUser(PanelRole.Customer);
        var (reseller, _, _) = await NewUser(PanelRole.Reseller);
        var (anotherAdmin, _, _) = await NewUser(PanelRole.Admin);
        var tenantA = "la-a-" + Guid.NewGuid().ToString("N")[..12]; var tenantB = "la-b-" + Guid.NewGuid().ToString("N")[..12];
        foreach (var t in new[] { tenantA, tenantB }) await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Login-as test',UTC_TIMESTAMP(6))", ("@t", t));
        await Sql("INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", ("@a", customer.ToString("D")), ("@t", tenantA));
        await Sql("INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", ("@a", admin.ToString("D")), ("@t", tenantB));

        var denied = Impersonation(anotherAdmin, admin);
        Check(await impersonation.StartAsync(admin, adminSession, anotherAdmin, denied) is null, "administrator was impersonated");
        Check(await impersonation.StartAsync(admin, adminSession, admin, Impersonation(admin, admin)) is null, "self impersonation allowed");
        Check(await impersonation.StartAsync(admin, adminSession, Guid.NewGuid(), Impersonation(customer, admin)) is null, "unknown target accepted");
        Check(await impersonation.StartAsync(customer, (await NewUser(PanelRole.Customer)).Session, reseller, Impersonation(reseller, customer)) is null, "customer started impersonation");
        Check(await impersonation.StartAsync(reseller, (await NewUser(PanelRole.Reseller)).Session, customer, Impersonation(customer, reseller)) is null, "reseller started impersonation");
        Check(await impersonation.StartAsync(admin, Guid.NewGuid(), customer, Impersonation(customer, admin)) is null, "unknown administrator session accepted");
        Check(await impersonation.StartAsync(admin, adminSession, customer, tokens.IssueSession(customer, TimeSpan.FromHours(3))) is null, "too long a session accepted");
        var (spare, spareSession, _) = await NewUser(PanelRole.Customer);
        Check(await impersonation.StartAsync(admin, spareSession, customer, Impersonation(customer, admin)) is null, "someone else's session used as the administrator session");
        await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", ("@a", spare.ToString("D")));
        Check(await impersonation.StartAsync(admin, adminSession, spare, Impersonation(spare, admin)) is null, "disabled target accepted");
        Check(await Count("SELECT COUNT(*) FROM panel_sessions WHERE impersonator_session_id=@s", ("@s", adminSession.ToString("D"))) == 0, "refused starts left sessions behind");

        var first = Impersonation(customer, admin);
        var grant = await impersonation.StartAsync(admin, adminSession, customer, first) ?? throw new Exception("login-as: eligible start refused");
        Check(grant.TargetId == customer && grant.TargetRole == PanelRole.Customer && grant.TargetUsername.StartsWith("la-", StringComparison.Ordinal), "grant does not describe the target");
        Check(await impersonation.AdministratorAsync(first.SessionId) == admin, "administrator not recorded");

        // --- The session is the target's session, bound to the administrator session -------------
        Check(await sessions.IsActiveAsync(customer, first.SessionId, true), "impersonation session not active");
        Check(!await sessions.IsActiveAsync(customer, first.SessionId), "impersonation session accepted without the impersonator claim");
        Check(!await sessions.IsActiveAsync(admin, first.SessionId, true), "impersonation session accepted for the administrator account");
        Check(!await sessions.IsActiveAsync(customer, adminSession, true), "a normal session accepted as impersonation");
        Check(await sessions.ExtendAsync(customer, first.SessionId, SessionPolicy.Default) is null, "impersonation session was extended");
        Check((await sessions.ListActiveAsync(customer)).All(s => s.SessionId != first.SessionId), "impersonation session listed to the target");
        Check(await Count("SELECT COUNT(*) FROM panel_trusted_devices WHERE account_id IN (@c,@a)", ("@c", customer.ToString("D")), ("@a", admin.ToString("D"))) == 0, "a trusted device was created");
        Check(await Count("SELECT COUNT(*) FROM panel_sessions WHERE session_id=@s AND device_id IS NULL AND expires_utc<=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 31 MINUTE)", ("@s", first.SessionId.ToString("D"))) == 1, "impersonation session has a device or too long a life");

        // Tenant isolation: the session acts as the target, so only the target's tenants are visible.
        var seen = await principals.LoadAsync(customer) ?? throw new Exception("login-as: target principal missing");
        Check(seen.Role == PanelRole.Customer && seen.TenantIds.SetEquals(new[] { tenantA }) && !AccessControl.CanAccess(seen, PanelPermission.SiteRead, tenantB) && !AccessControl.CanAccess(seen, PanelPermission.ServerRead), "tenant isolation differs from the target's");

        // One at a time: starting again revokes the earlier one.
        var second = Impersonation(reseller, admin);
        Check(await impersonation.StartAsync(admin, adminSession, reseller, second) is { TargetRole: PanelRole.Reseller }, "second start refused");
        Check(!await sessions.IsActiveAsync(customer, first.SessionId, true) && await sessions.IsActiveAsync(reseller, second.SessionId, true), "earlier impersonation session survived a new one");

        // Stop only ends an impersonation session.
        Check(!await impersonation.StopAsync(admin, adminSession), "stop touched a normal session");
        Check(await sessions.IsActiveAsync(admin, adminSession), "administrator session ended by stop");
        Check(await impersonation.StopAsync(reseller, second.SessionId) && !await sessions.IsActiveAsync(reseller, second.SessionId, true), "stop did not end the session");
        Check(!await impersonation.StopAsync(reseller, second.SessionId), "stop reported success twice");

        // Administrator side effects end the session.
        async Task<(Guid Admin, Guid AdminSession, IssuedSession Imp)> Fresh()
        {
            var (a, s, _) = await NewUser(PanelRole.Admin);
            var imp = Impersonation(customer, a);
            Check(await impersonation.StartAsync(a, s, customer, imp) is not null, "fixture start refused");
            return (a, s, imp);
        }
        var f1 = await Fresh();
        await sessions.RevokeAsync(f1.Admin, f1.AdminSession);
        Check(!await sessions.IsActiveAsync(customer, f1.Imp.SessionId, true), "impersonation survived revoking the administrator session");
        var f2 = await Fresh();
        Check(await impersonation.RevokeForAdminSessionAsync(f2.AdminSession) == 1 && !await sessions.IsActiveAsync(customer, f2.Imp.SessionId, true) && await sessions.IsActiveAsync(f2.Admin, f2.AdminSession), "sign-out revocation wrong");
        var f3 = await Fresh();
        await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", ("@a", f3.Admin.ToString("D")));
        Check(!await sessions.IsActiveAsync(customer, f3.Imp.SessionId, true), "impersonation survived disabling the administrator");
        var f4 = await Fresh();
        await Sql("UPDATE panel_accounts SET role_name='Customer' WHERE account_id=@a", ("@a", f4.Admin.ToString("D")));
        Check(!await sessions.IsActiveAsync(customer, f4.Imp.SessionId, true), "impersonation survived demoting the administrator");
        var f5 = await Fresh();
        await Sql("UPDATE panel_sessions SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 SECOND) WHERE session_id=@s", ("@s", f5.AdminSession.ToString("D")));
        Check(!await sessions.IsActiveAsync(customer, f5.Imp.SessionId, true), "impersonation survived the administrator session expiring");
        var f6 = await Fresh();
        await Sql("UPDATE panel_sessions SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 SECOND) WHERE session_id=@s", ("@s", f6.Imp.SessionId.ToString("D")));
        Check(!await sessions.IsActiveAsync(customer, f6.Imp.SessionId, true), "expired impersonation session still active");
        var f7 = await Fresh();
        await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", ("@a", customer.ToString("D")));
        Check(!await sessions.IsActiveAsync(customer, f7.Imp.SessionId, true), "impersonation survived disabling the target");
        await Sql("UPDATE panel_accounts SET enabled=1 WHERE account_id=@a", ("@a", customer.ToString("D")));
        Console.WriteLine("PASS login-as: step-up code, eligibility, no extension/device/listing, tenant isolation and revocation");
    }
}
