using Esc.Panel.Core;
using Esc.Panel.Data;

// ESC_PANEL_MFA_DISABLED at the store: password-only sign-in must not read, consume or change any stored MFA data,
// and switching back must restore the code requirement without re-enrolment.
internal static class MfaSwitchSmoke
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception("mfa-switch: " + message); }

    internal static async Task RunAsync(string db, MariaDbAccountStore accounts)
    {
        var tokens = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "mfa-switch-test", "mfa-switch-test");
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
        static string CodeFor(byte[] secret) => TotpAuthenticator.GenerateCode(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);

        var admin = await accounts.CreateAsync("mfa-sw-" + Guid.NewGuid().ToString("N")[..16], "disposable-mfa-switch-password-12345", PanelRole.Admin, "mfa-switch-tests");
        var secret = TotpAuthenticator.CreateSecret();
        var id = admin.ToString("D");
        await Sql("INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES(@a,@s,1,1,-1,UTC_TIMESTAMP(6))", ("@a", id), ("@s", protector.Protect(admin, secret)));
        var recoveryCode = new string('b', 32);
        await Sql("INSERT INTO account_recovery_codes(account_id,code_digest,created_utc) VALUES(@a,@d,UTC_TIMESTAMP(6))", ("@a", id), ("@d", System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(recoveryCode))));
        async Task<(string Secret, long Counter, long Recovery)> Snapshot()
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT HEX(encrypted_secret), last_counter, enabled FROM account_totp WHERE account_id=@a";
            cmd.Parameters.AddWithValue("@a", id);
            await using var reader = await cmd.ExecuteReaderAsync();
            Check(await reader.ReadAsync() && reader.GetInt32(2) == 1, "MFA enrolment lost");
            var snapshot = (reader.GetString(0), reader.GetInt64(1), 0L);
            await reader.CloseAsync();
            return (snapshot.Item1, snapshot.Item2, await Count("SELECT COUNT(*) FROM account_recovery_codes WHERE account_id=@a AND used_utc IS NULL", ("@a", id)));
        }
        var before = await Snapshot();

        // MFA on: no code, wrong code and recovery-less sign-in are refused.
        Check(!await totp.CreateLoginSessionAsync(admin, tokens.IssueSession(admin, TimeSpan.FromMinutes(10)), null, requireMfa: true), "sign-in without a code accepted while MFA is on");
        Check(!await totp.CreateLoginSessionAsync(admin, tokens.IssueSession(admin, TimeSpan.FromMinutes(10)), "000000", requireMfa: true), "wrong code accepted while MFA is on");

        // Switch on: password only, even when a wrong code or a valid recovery code is sent (the recovery code must stay unused), and nothing stored changes.
        foreach (var (code, recovery) in new (string?, string?)[] { (null, null), ("000000", null), (null, recoveryCode) })
        {
            var issued = tokens.IssueSession(admin, TimeSpan.FromMinutes(10));
            Check(await totp.CreateLoginSessionAsync(admin, issued, code, recoveryCode: recovery, requireMfa: false, skipMfa: true), "password-only sign-in refused");
            Check(await Count("SELECT COUNT(*) FROM panel_sessions WHERE session_id=@s AND account_id=@a AND revoked_utc IS NULL", ("@s", issued.SessionId.ToString("D")), ("@a", id)) == 1, "password-only session not stored");
        }
        // requireMfa is overridden by the switch (production sign-in passes both).
        Check(await totp.CreateLoginSessionAsync(admin, tokens.IssueSession(admin, TimeSpan.FromMinutes(10)), null, requireMfa: true, skipMfa: true), "production sign-in not overridden by the switch");
        var during = await Snapshot();
        Check(during == before, "stored MFA secret, counter or recovery codes changed by password-only sign-in");

        // An account that never enrolled signs in too (MFA enrolment is not forced).
        var plain = await accounts.CreateAsync("mfa-sw-plain-" + Guid.NewGuid().ToString("N")[..12], "disposable-mfa-switch-password-12345", PanelRole.Customer, "mfa-switch-tests");
        Check(!await totp.CreateLoginSessionAsync(plain, tokens.IssueSession(plain, TimeSpan.FromMinutes(10)), null, requireMfa: true), "unenrolled account signed in with MFA required");
        Check(await totp.CreateLoginSessionAsync(plain, tokens.IssueSession(plain, TimeSpan.FromMinutes(10)), null, requireMfa: true, skipMfa: true), "unenrolled account refused while MFA is off");

        // Switch off again: the old secret works with no re-enrolment, and codes are required once more.
        long? counter = null;
        Check(await totp.CreateLoginSessionAsync(admin, tokens.IssueSession(admin, TimeSpan.FromMinutes(10)), CodeFor(secret), requireMfa: true, verified: (c, _) => counter = c), "stored secret no longer works after the switch is removed");
        Check(counter.HasValue, "MFA code was not verified after the switch was removed");
        Check(!await totp.CreateLoginSessionAsync(admin, tokens.IssueSession(admin, TimeSpan.FromMinutes(10)), null, requireMfa: true), "code requirement not restored");

        // The switch also keeps log in as customer off (it needs a code).
        Check(!MfaPolicy.FromConfiguration(k => k == MfaPolicy.Setting ? "1" : null).Apply(LoginAsPolicy.Default).Enabled, "login-as stayed enabled with MFA off");
        Console.WriteLine("PASS MFA switch: password-only sign-in, secrets untouched, restored when removed");
    }
}
