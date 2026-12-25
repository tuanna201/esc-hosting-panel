namespace Esc.Panel.Core;

// Pure classification of a website's certificate for the SSL overview and the customer view. No I/O.
public static class SslHealth
{
    public const string None = "none", Pending = "pending", Failed = "failed", Expired = "expired", Critical = "critical", Expiring = "expiring", Valid = "valid";
    public const int CriticalDays = 7;

    public static int? DaysLeft(DateTime? notAfterUtc, DateTime nowUtc) =>
        notAfterUtc is null ? null : (int)Math.Floor((notAfterUtc.Value - nowUtc).TotalDays);

    // notAfterUtc: expiry of the newest issued certificate, if any. lastState/lastError: newest order of any kind.
    // Expiring = inside the renewal window; for an automatic site that means renewal is overdue or about to run.
    public static string Classify(DateTime? notAfterUtc, int renewBeforeDays, string? lastState, string? lastError, DateTime nowUtc)
    {
        var days = DaysLeft(notAfterUtc, nowUtc);
        if (days is not null)
        {
            if (days <= 0) return Expired;
            if (days <= CriticalDays) return Critical;
            if (days <= Math.Max(renewBeforeDays, CriticalDays + 1)) return Expiring;
            return Valid;
        }
        if (lastState is "queued" or "validating" or "finalizing" or "installing") return Pending;
        if (lastState is "failed" or "needsAttention" || !string.IsNullOrEmpty(lastError)) return Failed;
        return None;
    }

    // Notice thresholds: one notice when a certificate first has <=30, <=14, <=7 or <=1 day(s) left, and one when it has expired (0).
    // Only the bucket the certificate is in now is returned, so a certificate found at 5 days left gets the 7-day notice, not a burst of three.
    public static int? NoticeThreshold(DateTime notAfterUtc, DateTime nowUtc)
    {
        var left = notAfterUtc - nowUtc;
        if (left <= TimeSpan.Zero) return 0;
        if (left <= TimeSpan.FromDays(1)) return 1;
        if (left <= TimeSpan.FromDays(7)) return 7;
        if (left <= TimeSpan.FromDays(14)) return 14;
        if (left <= TimeSpan.FromDays(30)) return 30;
        return null;
    }

    // "Needs a person" ordering for the overview: worse first.
    public static int Severity(string status) => status switch { Expired => 0, Critical => 1, Failed => 2, Expiring => 3, Pending => 4, None => 5, _ => 6 };
}
