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
        Check(SslHealth.NoticeThreshold(now.AddDays(60), now) is null && SslHealth.NoticeThreshold(now.AddDays(31), now) is null, "no notice beyond 30 days");
        Check(SslHealth.NoticeThreshold(now.AddDays(30), now) == 30 && SslHealth.NoticeThreshold(now.AddDays(20), now) == 30, "30 bucket");
        Check(SslHealth.NoticeThreshold(now.AddDays(14), now) == 14 && SslHealth.NoticeThreshold(now.AddDays(8), now) == 14, "14 bucket");
        Check(SslHealth.NoticeThreshold(now.AddDays(7), now) == 7 && SslHealth.NoticeThreshold(now.AddDays(5), now) == 7, "7 bucket, no burst for skipped ones");
        Check(SslHealth.NoticeThreshold(now.AddHours(20), now) == 1 && SslHealth.NoticeThreshold(now.AddDays(1), now) == 1, "1 bucket");
        Check(SslHealth.NoticeThreshold(now, now) == 0 && SslHealth.NoticeThreshold(now.AddDays(-3), now) == 0, "expired bucket");
        Console.WriteLine("PASS ssl health");
    }
}
