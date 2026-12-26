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

        Console.WriteLine("PASS MFA switch policy");
    }
}
