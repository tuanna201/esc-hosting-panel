using Esc.Panel.Core;

internal static class MfaPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL mfa-policy " + name); }

    public static void Run()
    {
        // Off by default: only the exact value "1" turns MFA off.
        Check(!MfaPolicy.FromConfiguration(_ => null).Disabled, "default is MFA on");
        Check(MfaPolicy.FromConfiguration(k => k == "ESC_PANEL_MFA_DISABLED" ? "1" : null).Disabled, "1 switches MFA off");
        Check(MfaPolicy.FromConfiguration(k => k == "ESC_PANEL_MFA_DISABLED" ? " 1 " : null).Disabled, "trimmed 1 switches MFA off");
        foreach (var other in new[] { "", "0", "true", "yes", "on", "2", "disabled" })
            Check(!MfaPolicy.FromConfiguration(k => k == "ESC_PANEL_MFA_DISABLED" ? other : null).Disabled, "'" + other + "' keeps MFA on");
        Check(!MfaPolicy.FromConfiguration(k => k == "ESC_PANEL_LOGIN_AS" ? "1" : null).Disabled, "only the MFA setting counts");

        // Log in as customer needs a code, so the switch turns it off; with MFA on it is left as configured.
        var off = new MfaPolicy(true); var on = MfaPolicy.Default;
        Check(!off.Apply(LoginAsPolicy.Default).Enabled, "login-as off while MFA is off");
        Check(off.Apply(LoginAsPolicy.Default).Lifetime == LoginAsPolicy.DefaultLifetime, "login-as lifetime kept");
        Check(on.Apply(LoginAsPolicy.Default).Enabled, "login-as unchanged while MFA is on");
        Check(!on.Apply(new LoginAsPolicy(false, TimeSpan.FromMinutes(10))).Enabled, "disabled login-as stays disabled");
        Console.WriteLine("PASS MFA switch policy");
    }
}
