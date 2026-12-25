namespace Esc.Panel.Core;

// Rules for "log in as customer/reseller" (administrator impersonation). Pure functions so they can be
// unit tested; the API and the stores enforce the same rules again in SQL / middleware.
//   - only an Admin may start it, and only for an enabled Customer or Reseller (never another Admin, never oneself);
//   - the session is short and fixed: it is never extended and never creates a trusted device;
//   - while it lasts, sign-in credential routes (password, MFA, devices, sessions) and credential/key
//     administration routes are refused, so the target's way to sign in cannot be changed.
public sealed record LoginAsPolicy(bool Enabled, TimeSpan Lifetime)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);
    public const string StartPath = "/api/v1/auth/impersonation/start";
    public const string StopPath = "/api/v1/auth/impersonation/stop";
    public const string BlockedCode = "login_as_restricted";

    public static LoginAsPolicy Default { get; } = new(true, DefaultLifetime);

    // ESC_PANEL_LOGIN_AS=0 turns the feature off; ESC_PANEL_LOGIN_AS_MINUTES (5-60, default 30) sets the fixed lifetime.
    public static LoginAsPolicy FromConfiguration(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var enabled = !string.Equals(read("ESC_PANEL_LOGIN_AS")?.Trim(), "0", StringComparison.Ordinal);
        var text = read("ESC_PANEL_LOGIN_AS_MINUTES");
        if (string.IsNullOrWhiteSpace(text)) return new(enabled, DefaultLifetime);
        if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) || minutes is < 5 or > 60)
            throw new InvalidOperationException("ESC_PANEL_LOGIN_AS_MINUTES must be an integer from 5 to 60.");
        return new(enabled, TimeSpan.FromMinutes(minutes));
    }

    public static bool CanImpersonate(PanelRole actor, PanelRole target, Guid actorId, Guid targetId) =>
        actor == PanelRole.Admin && target is PanelRole.Customer or PanelRole.Reseller && actorId != Guid.Empty && targetId != Guid.Empty && actorId != targetId;

    // What an impersonation session may NOT call. Everything else behaves exactly as for the target account.
    public static bool IsBlocked(string method, string? path)
    {
        var p = (path ?? "").TrimEnd('/');
        bool Under(string prefix) => p.Equals(prefix, StringComparison.OrdinalIgnoreCase) || p.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
        if (Under("/api/v1/auth"))
            return !(Verb.IsGet(method) && p.Equals("/api/v1/auth/me", StringComparison.OrdinalIgnoreCase)) &&
                   !(Verb.IsPost(method) && p.Equals(StopPath, StringComparison.OrdinalIgnoreCase));
        return Under("/api/v1/admin/accounts") || Under("/api/v1/admin/partner-clients") || Under("/api/v1/admin/integrations");
    }

    // Every request that can change state is audited; reads are not (the session itself is audited at start and stop).
    public static bool IsAudited(string method) => !(Verb.IsGet(method) || Verb.IsHead(method) || Verb.IsOptions(method));

    private static class Verb
    {
        public static bool IsGet(string m) => string.Equals(m, "GET", StringComparison.OrdinalIgnoreCase);
        public static bool IsHead(string m) => string.Equals(m, "HEAD", StringComparison.OrdinalIgnoreCase);
        public static bool IsOptions(string m) => string.Equals(m, "OPTIONS", StringComparison.OrdinalIgnoreCase);
        public static bool IsPost(string m) => string.Equals(m, "POST", StringComparison.OrdinalIgnoreCase);
    }
}
