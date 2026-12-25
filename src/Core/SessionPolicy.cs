namespace Esc.Panel.Core;

// Session and trusted-device lifetimes. Every value is configurable; the defaults
// favour a working day of use without a hidden logout, yet keep an unattended
// admin browser short-lived.
//   Idle     - how long a session stays valid without activity (the web app
//              extends it while the user is active and warns before it ends).
//   MaxLifetime - hard cap from sign-in; the session cannot be extended past it.
//   DeviceTrust / AdminDeviceTrust - how long a remembered device may re-open a
//              session without password and authenticator code. This is also the
//              longest period after which MFA is asked again.
public sealed record SessionPolicy(TimeSpan Idle, TimeSpan MaxLifetime, TimeSpan DeviceTrust, TimeSpan AdminDeviceTrust)
{
    public static readonly TimeSpan MaxIdle = TimeSpan.FromHours(2);
    public static readonly TimeSpan WarnBefore = TimeSpan.FromMinutes(2);
    public const int MaxDevicesPerAccount = 10;

    public static SessionPolicy Default { get; } = new(TimeSpan.FromMinutes(30), TimeSpan.FromHours(12), TimeSpan.FromDays(14), TimeSpan.FromDays(7));

    public static SessionPolicy FromConfiguration(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var idle = Read(read, "ESC_PANEL_SESSION_IDLE_MINUTES", 5, 120, (int)Default.Idle.TotalMinutes);
        var max = Read(read, "ESC_PANEL_SESSION_MAX_HOURS", 1, 24, (int)Default.MaxLifetime.TotalHours);
        var days = Read(read, "ESC_PANEL_DEVICE_TRUST_DAYS", 0, 30, (int)Default.DeviceTrust.TotalDays);
        var adminDays = Read(read, "ESC_PANEL_DEVICE_TRUST_ADMIN_DAYS", 0, 30, Math.Min(days, (int)Default.AdminDeviceTrust.TotalDays));
        if (TimeSpan.FromMinutes(idle) > TimeSpan.FromHours(max))
            throw new InvalidOperationException("ESC_PANEL_SESSION_IDLE_MINUTES must not exceed ESC_PANEL_SESSION_MAX_HOURS.");
        if (adminDays > days)
            throw new InvalidOperationException("ESC_PANEL_DEVICE_TRUST_ADMIN_DAYS must not exceed ESC_PANEL_DEVICE_TRUST_DAYS.");
        return new(TimeSpan.FromMinutes(idle), TimeSpan.FromHours(max), TimeSpan.FromDays(days), TimeSpan.FromDays(adminDays));
    }

    // The window for a new trusted device; zero means the feature is off for that role.
    public TimeSpan DeviceWindow(bool admin) => admin ? AdminDeviceTrust : DeviceTrust;

    // Next expiry when the session is touched at nowUtc: sliding idle window, never past the hard cap.
    public DateTime NextExpiry(DateTime createdUtc, DateTime nowUtc)
    {
        var sliding = nowUtc + Idle;
        var cap = createdUtc + MaxLifetime;
        return sliding < cap ? sliding : cap;
    }

    private static int Read(Func<string, string?> read, string name, int min, int max, int fallback)
    {
        var text = read(name);
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new InvalidOperationException($"{name} must be an integer from {min} to {max}.");
        return value;
    }
}

// A short, non-identifying description of a browser for the trusted-device list.
public static class DeviceLabel
{
    public static string From(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Unknown device";
        var ua = userAgent.Length > 512 ? userAgent[..512] : userAgent;
        var browser = ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge"
            : ua.Contains("OPR/", StringComparison.Ordinal) ? "Opera"
            : ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox"
            : ua.Contains("Chrome/", StringComparison.Ordinal) || ua.Contains("CriOS/", StringComparison.Ordinal) ? "Chrome"
            : ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari" : "Browser";
        var os = ua.Contains("Windows", StringComparison.Ordinal) ? "Windows"
            : ua.Contains("Android", StringComparison.Ordinal) ? "Android"
            : ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPad", StringComparison.Ordinal) ? "iOS"
            : ua.Contains("Mac OS X", StringComparison.Ordinal) || ua.Contains("Macintosh", StringComparison.Ordinal) ? "macOS"
            : ua.Contains("Linux", StringComparison.Ordinal) ? "Linux" : "unknown OS";
        return browser + " · " + os;
    }
}
