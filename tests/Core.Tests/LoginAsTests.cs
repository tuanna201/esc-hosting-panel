using Esc.Panel.Core;
using Esc.Panel.Data;

internal static class LoginAsTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL login-as " + name); }

    public static void Run()
    {
        // Configuration.
        var def = LoginAsPolicy.FromConfiguration(_ => null);
        Check(def.Enabled && def.Lifetime == TimeSpan.FromMinutes(30), "defaults");
        Check(!LoginAsPolicy.FromConfiguration(k => k == "ESC_PANEL_LOGIN_AS" ? "0" : null).Enabled, "switch off");
        Check(LoginAsPolicy.FromConfiguration(k => k == "ESC_PANEL_LOGIN_AS_MINUTES" ? "15" : null).Lifetime == TimeSpan.FromMinutes(15), "custom minutes");
        foreach (var bad in new[] { "4", "61", "abc", "-5", "" + 1e3 })
        {
            try { LoginAsPolicy.FromConfiguration(k => k == "ESC_PANEL_LOGIN_AS_MINUTES" ? bad : null); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("FAIL login-as minutes accepted " + bad);
        }

        // Who may impersonate whom.
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        Check(LoginAsPolicy.CanImpersonate(PanelRole.Admin, PanelRole.Customer, a, b), "admin -> customer");
        Check(LoginAsPolicy.CanImpersonate(PanelRole.Admin, PanelRole.Reseller, a, b), "admin -> reseller");
        Check(!LoginAsPolicy.CanImpersonate(PanelRole.Admin, PanelRole.Admin, a, b), "admin -> admin refused");
        Check(!LoginAsPolicy.CanImpersonate(PanelRole.Admin, PanelRole.Customer, a, a), "self refused");
        Check(!LoginAsPolicy.CanImpersonate(PanelRole.Reseller, PanelRole.Customer, a, b), "reseller cannot");
        Check(!LoginAsPolicy.CanImpersonate(PanelRole.Customer, PanelRole.Customer, a, b), "customer cannot");
        Check(!LoginAsPolicy.CanImpersonate(PanelRole.Admin, PanelRole.Customer, Guid.Empty, b), "empty actor refused");

        // Routes an impersonation session may not call.
        foreach (var (method, path) in new[] {
            ("POST", "/api/v1/auth/mfa/begin"), ("POST", "/api/v1/auth/mfa/confirm"), ("POST", "/api/v1/auth/reset-password"),
            ("POST", "/api/v1/auth/logout"), ("POST", "/api/v1/auth/session/extend"), ("GET", "/api/v1/auth/devices"),
            ("DELETE", "/api/v1/auth/devices/" + a), ("GET", "/api/v1/auth/sessions"), ("DELETE", "/api/v1/auth/sessions/" + a),
            ("POST", LoginAsPolicy.StartPath), ("POST", "/API/V1/AUTH/MFA/BEGIN"), ("POST", "/api/v1/auth/mfa/begin/"),
            ("POST", "/api/v1/admin/accounts"), ("PUT", "/api/v1/admin/accounts/" + a + "/role"), ("PUT", "/api/v1/admin/accounts/" + a + "/enabled"),
            ("GET", "/api/v1/admin/accounts"), ("POST", "/api/v1/admin/partner-clients"), ("PUT", "/api/v1/admin/integrations/member/products"),
            ("GET", "/api/v1/auth/me/x"), ("POST", "/api/v1/auth/me"), ("GET", LoginAsPolicy.StopPath) })
            Check(LoginAsPolicy.IsBlocked(method, path), "blocked " + method + " " + path);
        // Everything the target can normally do stays available.
        foreach (var (method, path) in new[] {
            ("GET", "/api/v1/auth/me"), ("POST", LoginAsPolicy.StopPath), ("GET", "/api/v1/tenants/acme/websites"),
            ("POST", "/api/v1/tenants/acme/websites"), ("GET", "/api/v1/admin/customers"), ("GET", "/api/v1/admin/resellers"),
            ("GET", "/api/v1/authors"), ("GET", "/api/v1/administrators") })
            Check(!LoginAsPolicy.IsBlocked(method, path), "allowed " + method + " " + path);

        Check(LoginAsPolicy.IsAudited("POST") && LoginAsPolicy.IsAudited("put") && LoginAsPolicy.IsAudited("DELETE") && LoginAsPolicy.IsAudited("PATCH"), "writes audited");
        Check(!LoginAsPolicy.IsAudited("GET") && !LoginAsPolicy.IsAudited("HEAD") && !LoginAsPolicy.IsAudited("OPTIONS"), "reads not audited");

        // The production sign-in host forwards exactly the two login-as routes.
        Check(PublicPanelSignIn.Allows("panel.example.com", true, "panel.example.com", null, "POST", LoginAsPolicy.StartPath) &&
              PublicPanelSignIn.Allows("panel.example.com", true, "panel.example.com", null, "POST", LoginAsPolicy.StopPath) &&
              !PublicPanelSignIn.Allows("panel.example.com", true, "panel.example.com", null, "GET", LoginAsPolicy.StartPath) &&
              !PublicPanelSignIn.Allows("panel.example.com", false, "panel.example.com", null, "POST", LoginAsPolicy.StartPath), "production routes");

        // The impersonator claim is signed and consistent.
        var tokens = new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "login-as", "login-as");
        var normal = tokens.IssueSession(b, TimeSpan.FromMinutes(30));
        Check(tokens.ValidateSession(normal.AccessToken) is { ImpersonatorId: null } n && n.AccountId == b, "normal token has no impersonator");
        var imp = tokens.IssueSession(b, TimeSpan.FromMinutes(30), impersonatorId: a);
        var seen = tokens.ValidateSession(imp.AccessToken);
        Check(seen is not null && seen.AccountId == b && seen.ImpersonatorId == a && seen.SessionId == imp.SessionId, "impersonation token carries the administrator");
        Check(imp.ExpiresUtc == imp.TokenExpiresUtc, "impersonation token has no extension window");
        var tampered = imp.AccessToken[..^2] + (imp.AccessToken[^2] == 'A' ? "B" : "A") + imp.AccessToken[^1];
        Check(tokens.ValidateSession(tampered) is null, "tampered token refused");
        Check(tokens.ValidateSession(imp.AccessToken) is not null && new SessionTokenService(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), "login-as", "login-as").ValidateSession(imp.AccessToken) is null, "other key refused");
        Console.WriteLine("PASS login-as policy: eligibility, blocked routes, audit scope and signed impersonator claim");
    }
}
