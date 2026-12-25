using Esc.Panel.Core;
using Esc.Panel.Data;

internal static class SessionPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static void Rejects(Dictionary<string, string> values, string name)
    {
        try { SessionPolicy.FromConfiguration(k => values.GetValueOrDefault(k)); }
        catch (InvalidOperationException) { return; }
        throw new Exception("FAIL " + name);
    }

    public static void Run()
    {
        var empty = SessionPolicy.FromConfiguration(_ => null);
        Check(empty == SessionPolicy.Default && empty.Idle == TimeSpan.FromMinutes(30) && empty.MaxLifetime == TimeSpan.FromHours(12) &&
            empty.DeviceTrust == TimeSpan.FromDays(14) && empty.AdminDeviceTrust == TimeSpan.FromDays(7), "session defaults");
        var custom = SessionPolicy.FromConfiguration(k => k switch
        {
            "ESC_PANEL_SESSION_IDLE_MINUTES" => "45", "ESC_PANEL_SESSION_MAX_HOURS" => "8",
            "ESC_PANEL_DEVICE_TRUST_DAYS" => "30", "ESC_PANEL_DEVICE_TRUST_ADMIN_DAYS" => "0", _ => null
        });
        Check(custom.Idle == TimeSpan.FromMinutes(45) && custom.MaxLifetime == TimeSpan.FromHours(8) &&
            custom.DeviceWindow(false) == TimeSpan.FromDays(30) && custom.DeviceWindow(true) == TimeSpan.Zero, "session configuration");
        var shortTrust = SessionPolicy.FromConfiguration(k => k == "ESC_PANEL_DEVICE_TRUST_DAYS" ? "3" : null);
        Check(shortTrust.AdminDeviceTrust == TimeSpan.FromDays(3), "admin trust follows a shorter user trust");
        Rejects(new() { ["ESC_PANEL_SESSION_IDLE_MINUTES"] = "4" }, "idle below minimum");
        Rejects(new() { ["ESC_PANEL_SESSION_IDLE_MINUTES"] = "121" }, "idle above maximum");
        Rejects(new() { ["ESC_PANEL_SESSION_IDLE_MINUTES"] = "abc" }, "idle not a number");
        Rejects(new() { ["ESC_PANEL_SESSION_IDLE_MINUTES"] = "-30" }, "idle negative");
        Rejects(new() { ["ESC_PANEL_SESSION_MAX_HOURS"] = "25" }, "max above 24h");
        Rejects(new() { ["ESC_PANEL_SESSION_IDLE_MINUTES"] = "120", ["ESC_PANEL_SESSION_MAX_HOURS"] = "1" }, "idle beyond hard cap is accepted only when it fits");
        Rejects(new() { ["ESC_PANEL_DEVICE_TRUST_DAYS"] = "31" }, "device trust above 30 days");
        Rejects(new() { ["ESC_PANEL_DEVICE_TRUST_DAYS"] = "5", ["ESC_PANEL_DEVICE_TRUST_ADMIN_DAYS"] = "6" }, "admin trust above user trust");

        var created = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        Check(empty.NextExpiry(created, created) == created.AddMinutes(30), "first expiry is the idle window");
        Check(empty.NextExpiry(created, created.AddHours(2)) == created.AddHours(2).AddMinutes(30), "activity slides the window");
        Check(empty.NextExpiry(created, created.AddHours(11).AddMinutes(50)) == created.AddHours(12), "sliding stops at the hard cap");
        Check(empty.NextExpiry(created, created.AddHours(13)) == created.AddHours(12), "past the cap never extends");

        Check(DeviceLabel.From("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36 Edg/130.0") == "Edge · Windows", "label edge");
        Check(DeviceLabel.From("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605 (KHTML, like Gecko) Version/17 Safari/605") == "Safari · macOS", "label safari");
        Check(DeviceLabel.From(null) == "Unknown device" && DeviceLabel.From(new string('x', 5000)).Length < 40, "label bounded");

        // Token handling: the JWT lives for the hard cap while the session row slides.
        var tokens = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "esc-test", "esc-panel");
        var account = Guid.NewGuid();
        var issued = tokens.IssueSession(account, empty.MaxLifetime, empty.Idle);
        Check(tokens.ValidateSession(issued.AccessToken)?.SessionId == issued.SessionId, "long-lived token validates");
        Check(issued.ExpiresUtc < issued.TokenExpiresUtc && issued.TokenExpiresUtc - issued.ExpiresUtc > TimeSpan.FromHours(11), "idle expiry precedes the token cap");
        foreach (var bad in new Action[] {
            () => tokens.IssueSession(account, TimeSpan.FromHours(25)),
            () => tokens.IssueSession(account, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(31)),
            () => tokens.IssueSession(account, TimeSpan.FromMinutes(30), TimeSpan.Zero) })
        {
            try { bad(); throw new Exception("FAIL invalid token parameters accepted"); } catch (ArgumentException) { }
        }

        // Device cookie format.
        var id = Guid.NewGuid();
        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var cookie = MariaDbTrustedDeviceStore.NewCookie(id, secret);
        Check(cookie.Length == 76 && MariaDbTrustedDeviceStore.TryParse(cookie, out var parsedId, out var parsedSecret) && parsedId == id && parsedSecret.SequenceEqual(secret), "device cookie round trip");
        Check(!MariaDbTrustedDeviceStore.TryParse(null, out _, out _) && !MariaDbTrustedDeviceStore.TryParse(cookie[..75], out _, out _) &&
            !MariaDbTrustedDeviceStore.TryParse(cookie.Replace('.', '-'), out _, out _) && !MariaDbTrustedDeviceStore.TryParse(new string('!', 76), out _, out _), "device cookie malformed");
        Console.WriteLine("PASS session policy, sliding expiry, token lifetimes and device cookie format");
    }
}
