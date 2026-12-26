namespace Esc.Panel.Core;

// Temporary, reversible "MFA off" switch. ESC_PANEL_MFA_DISABLED=1 (exactly "1"; anything else, or unset, keeps MFA on)
// lets sign-in finish with the password alone and hides the MFA screens. Stored authenticator secrets and recovery
// codes are never read, changed or deleted by the switch, so removing the setting restores the old behaviour
// without re-enrolment. While it is on, "log in as customer/reseller" asks for the administrator's password again instead of a fresh code.
public sealed record MfaPolicy(bool Disabled)
{
    public const string Setting = "ESC_PANEL_MFA_DISABLED";

    public static MfaPolicy Default { get; } = new(false);

    public static MfaPolicy FromConfiguration(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new(string.Equals(read(Setting)?.Trim(), "1", StringComparison.Ordinal));
    }
}
