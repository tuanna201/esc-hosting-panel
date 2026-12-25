using Esc.Panel.Core;

internal static class SslHealthTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL ssl-health " + name); }
    public static void Run()
    {
        var now = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        Check(SslHealth.Classify(now.AddDays(60), 30, "issued", null, now) == SslHealth.Valid, "valid");
        Check(SslHealth.Classify(now.AddDays(20), 30, "issued", null, now) == SslHealth.Expiring, "expiring in renew window");
        Check(SslHealth.Classify(now.AddDays(5), 30, "issued", null, now) == SslHealth.Critical, "critical");
        Check(SslHealth.Classify(now.AddDays(-1), 30, "issued", null, now) == SslHealth.Expired, "expired");
        Check(SslHealth.Classify(now, 30, "issued", null, now) == SslHealth.Expired, "expires now is expired");
        Check(SslHealth.Classify(now.AddDays(8), 3, "issued", null, now) == SslHealth.Expiring && SslHealth.Classify(now.AddDays(9), 3, "issued", null, now) == SslHealth.Valid, "window never below critical+1");
        Check(SslHealth.Classify(null, 30, "queued", null, now) == SslHealth.Pending, "pending");
        Check(SslHealth.Classify(null, 30, "failed", "acme-failed", now) == SslHealth.Failed, "failed");
        Check(SslHealth.Classify(null, 30, null, null, now) == SslHealth.None, "none");
        Check(SslHealth.Classify(now.AddDays(60), 30, "failed", "x", now) == SslHealth.Valid, "old cert still valid after failed renewal");
        Check(SslHealth.DaysLeft(null, now) is null && SslHealth.DaysLeft(now.AddHours(36), now) == 1, "days left");
        Check(SslHealth.Severity(SslHealth.Expired) < SslHealth.Severity(SslHealth.Expiring) && SslHealth.Severity(SslHealth.Expiring) < SslHealth.Severity(SslHealth.Valid), "severity order");
        Console.WriteLine("PASS ssl health");
    }
}
