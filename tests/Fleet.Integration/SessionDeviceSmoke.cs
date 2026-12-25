using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

// Sliding session expiry and "remember this device" against a disposable MariaDB.
internal static class SessionDeviceSmoke
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static async Task RunAsync(string db, MariaDbAccountStore accounts, Guid admin, Guid adminSession)
    {
        var sessions = new MariaDbSessionStore(db);
        var devices = new MariaDbTrustedDeviceStore(db);
        var tokens = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "device-test", "device-test");
        var policy = SessionPolicy.Default;
        await using var conn = MariaDbConnections.Create(db);
        await conn.OpenAsync();
        async Task Sql(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            return await cmd.ExecuteScalarAsync();
        }
        async Task<(Guid Id, Guid Session)> NewUser(bool mfa = true, PanelRole role = PanelRole.Customer)
        {
            var id = await accounts.CreateAsync("sess-" + Guid.NewGuid().ToString("N"), "disposable-session-password-12345", role, "session-tests");
            if (mfa) await Sql("INSERT INTO account_totp (account_id,encrypted_secret,key_version,enabled,last_counter,created_utc) VALUES (@a,@s,1,1,1,UTC_TIMESTAMP(6))", ("@a", id.ToString("D")), ("@s", new byte[32]));
            var issued = tokens.IssueSession(id, TimeSpan.FromMinutes(10));
            Check(await sessions.CreateAsync(id, issued.SessionId, issued.ExpiresUtc), "Session fixture failed.");
            return (id, issued.SessionId);
        }

        // --- Sliding extension -------------------------------------------------
        var (user, session) = await NewUser();
        var first = await sessions.ExtendAsync(user, session, policy) ?? throw new Exception("Active session was not extended.");
        Check(first.ExpiresUtc > DateTime.UtcNow.AddMinutes(28) && first.ExpiresUtc <= DateTime.UtcNow.AddMinutes(31), "Extension did not slide the idle window.");
        Check(first.MaxUtc > DateTime.UtcNow.AddHours(11) && first.MaxUtc <= DateTime.UtcNow.AddHours(12).AddMinutes(1), "Extension reported the wrong hard cap.");
        var shorter = SessionPolicy.FromConfiguration(k => k == "ESC_PANEL_SESSION_IDLE_MINUTES" ? "5" : null);
        var second = await sessions.ExtendAsync(user, session, shorter) ?? throw new Exception("Second extension failed.");
        Check(second.ExpiresUtc >= first.ExpiresUtc, "Extension shortened the session.");
        // Near the hard cap the expiry stops at the cap.
        await Sql("UPDATE panel_sessions SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 715 MINUTE),expires_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 MINUTE) WHERE session_id=@s", ("@s", session.ToString("D")));
        var capped = await sessions.ExtendAsync(user, session, policy) ?? throw new Exception("Session near the cap was not extended.");
        Check(capped.ExpiresUtc <= DateTime.UtcNow.AddMinutes(5).AddSeconds(5) && capped.ExpiresUtc >= DateTime.UtcNow.AddMinutes(4), "Extension passed the hard cap.");
        // A session already past a (lowered) cap keeps its remaining time but is never extended; expired, revoked and disabled sessions cannot be extended.
        await Sql("UPDATE panel_sessions SET created_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 13 HOUR),expires_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE) WHERE session_id=@s", ("@s", session.ToString("D")));
        var pastCap = await sessions.ExtendAsync(user, session, policy);
        Check(pastCap is not null && pastCap.ExpiresUtc <= DateTime.UtcNow.AddMinutes(10).AddSeconds(5) && pastCap.MaxUtc < DateTime.UtcNow, "Session past the hard cap was extended.");
        var (user2, session2) = await NewUser();
        await Sql("UPDATE panel_sessions SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 SECOND) WHERE session_id=@s", ("@s", session2.ToString("D")));
        Check(await sessions.ExtendAsync(user2, session2, policy) is null, "Expired session was revived.");
        var (user3, session3) = await NewUser();
        await sessions.RevokeAsync(user3, session3);
        Check(await sessions.ExtendAsync(user3, session3, policy) is null, "Revoked session was extended.");
        var (user4, session4) = await NewUser();
        await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", ("@a", user4.ToString("D")));
        Check(await sessions.ExtendAsync(user4, session4, policy) is null, "Disabled account session was extended.");
        Check(await sessions.ExtendAsync(user, Guid.NewGuid(), policy) is null && await sessions.ExtendAsync(user2, session, policy) is null, "Foreign session was extended.");

        // --- Trusted devices ---------------------------------------------------
        var (owner, ownerSession) = await NewUser();
        var grant = await devices.CreateAsync(owner, ownerSession, TimeSpan.FromDays(14), "Chrome · Windows", null) ?? throw new Exception("Device was not created.");
        MariaDbTrustedDeviceStore.TryParse(grant.Cookie, out var deviceId, out var secret);
        Check(deviceId == grant.DeviceId, "Device cookie does not carry the device id.");
        Check(await Scalar("SELECT COUNT(*) FROM panel_trusted_devices WHERE HEX(secret_digest)=@plain OR @cookie LIKE CONCAT('%',HEX(secret_digest),'%')", ("@plain", Convert.ToHexString(secret)), ("@cookie", grant.Cookie)) is 0L, "Device secret stored in clear.");
        Check((string?)await Scalar("SELECT device_id FROM panel_sessions WHERE session_id=@s", ("@s", ownerSession.ToString("D"))) == deviceId.ToString("D"), "Login session not linked to the device.");

        var resumed = await devices.ResumeAsync(grant.Cookie, tokens, policy, requireMfa: true) ?? throw new Exception("Valid device was refused.");
        Check(resumed.AccountId == owner && await sessions.IsActiveAsync(owner, resumed.Session.SessionId) && resumed.DeviceExpiresUtc > DateTime.UtcNow.AddDays(13), "Resumed session invalid.");
        Check(tokens.ValidateSession(resumed.Session.AccessToken)?.SessionId == resumed.Session.SessionId, "Resumed token invalid.");

        var tampered = (byte[])secret.Clone(); tampered[0] ^= 1;
        Check(await devices.ResumeAsync(MariaDbTrustedDeviceStore.NewCookie(deviceId, tampered), tokens, policy, true) is null, "Wrong device secret accepted.");
        Check(await devices.ResumeAsync(MariaDbTrustedDeviceStore.NewCookie(Guid.NewGuid(), secret), tokens, policy, true) is null, "Unknown device accepted.");
        Check(await devices.ResumeAsync("garbage", tokens, policy, true) is null && await devices.ResumeAsync(null, tokens, policy, true) is null, "Malformed cookie accepted.");

        // MFA must still be enabled; the MFA window ends with the device expiry.
        await Sql("UPDATE account_totp SET enabled=0 WHERE account_id=@a", ("@a", owner.ToString("D")));
        Check(await devices.ResumeAsync(grant.Cookie, tokens, policy, requireMfa: true) is null, "Device resumed after MFA was disabled.");
        await Sql("UPDATE account_totp SET enabled=1 WHERE account_id=@a", ("@a", owner.ToString("D")));
        await Sql("UPDATE panel_trusted_devices SET expires_utc=DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 1 SECOND) WHERE device_id=@d", ("@d", deviceId.ToString("D")));
        Check(await devices.ResumeAsync(grant.Cookie, tokens, policy, true) is null, "Device resumed after the MFA window ended.");
        Check((await devices.ListAsync(owner)).All(d => d.DeviceId != deviceId), "Expired device still listed.");
        await Sql("UPDATE panel_trusted_devices SET expires_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 DAY) WHERE device_id=@d", ("@d", deviceId.ToString("D")));
        Check(await devices.ResumeAsync(grant.Cookie, tokens, policy, true) is not null, "Device fixture restore failed.");

        // Revocation by the owner kills the device and its sessions; another account cannot revoke it.
        Check(!await devices.RevokeAsync(user, deviceId), "A different account revoked the device.");
        Check(await devices.RevokeAsync(owner, deviceId), "Owner could not revoke the device.");
        Check(await devices.ResumeAsync(grant.Cookie, tokens, policy, true) is null, "Revoked device resumed.");
        Check(!await sessions.IsActiveAsync(owner, resumed.Session.SessionId) && !await sessions.IsActiveAsync(owner, ownerSession), "Sessions of a revoked device stayed active.");
        Check(!await devices.RevokeAsync(owner, deviceId), "Device revoked twice.");

        // A new login from the same browser replaces its old device.
        var (replacer, replacerSession) = await NewUser();
        var old = await devices.CreateAsync(replacer, replacerSession, TimeSpan.FromDays(14), "Firefox · Linux", null) ?? throw new Exception("Device A failed.");
        var next = await devices.CreateAsync(replacer, replacerSession, TimeSpan.FromDays(14), "Firefox · Linux", old.Cookie) ?? throw new Exception("Device B failed.");
        Check(await devices.ResumeAsync(old.Cookie, tokens, policy, true) is null && await devices.ResumeAsync(next.Cookie, tokens, policy, true) is not null, "Replaced device still valid.");

        // At most ten devices per account; the oldest are dropped.
        var (many, manySession) = await NewUser();
        var cookies = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(15);
            cookies.Add((await devices.CreateAsync(many, manySession, TimeSpan.FromDays(7), "Browser · unknown OS", null))!.Cookie);
        }
        Check((await devices.ListAsync(many)).Count == SessionPolicy.MaxDevicesPerAccount, "Device count not bounded.");
        Check(await devices.ResumeAsync(cookies[0], tokens, policy, true) is null && await devices.ResumeAsync(cookies[11], tokens, policy, true) is not null, "Oldest device was not dropped.");

        // Security changes revoke devices: disabling the account and changing its role.
        var (target, targetSession) = await NewUser();
        var targetDevice = await devices.CreateAsync(target, targetSession, TimeSpan.FromDays(7), "Chrome · macOS", null) ?? throw new Exception("Target device failed.");
        var adminStore = new MariaDbAccountAdminStore(db);
        Check(await adminStore.SetRoleAsync(admin, adminSession, target, PanelRole.Reseller) == AccountStateResult.Success, "Role change failed.");
        Check(await devices.ResumeAsync(targetDevice.Cookie, tokens, policy, true) is null, "Device survived a role change.");
        var (target2, target2Session) = await NewUser();
        var target2Device = await devices.CreateAsync(target2, target2Session, TimeSpan.FromDays(7), "Chrome · macOS", null) ?? throw new Exception("Target 2 device failed.");
        Check(await adminStore.SetEnabledAsync(admin, adminSession, target2, false) == AccountStateResult.Success, "Disable failed.");
        Check(await devices.ResumeAsync(target2Device.Cookie, tokens, policy, true) is null && (await devices.ListAsync(target2)).Count == 0, "Device survived account disable.");
        Console.WriteLine("PASS sliding session expiry, hard cap and trusted-device lifecycle");
    }
}
