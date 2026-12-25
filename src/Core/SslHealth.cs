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

    // "Needs a person" ordering for the overview: worse first.
    public static int Severity(string status) => status switch { Expired => 0, Critical => 1, Failed => 2, Expiring => 3, Pending => 4, None => 5, _ => 6 };
}
