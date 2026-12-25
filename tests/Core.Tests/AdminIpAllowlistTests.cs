using System.Net;
using Esc.Panel.Core;

internal static class AdminIpAllowlistTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL admin-ip-allowlist " + name); }
    public static void Run()
    {
        Check(AdminIpAllowlist.TryParse(null, out var off) && off is null, "unset is off");
        Check(AdminIpAllowlist.TryParse("  ", out off) && off is null, "blank is off");
        Check(AdminIpAllowlist.TryParse("203.0.113.5, 10.0.0.0/8;2001:db8::/32", out var l) && l is { Count: 3 }, "parse");
        Check(l!.Allows(IPAddress.Parse("203.0.113.5")) && !l.Allows(IPAddress.Parse("203.0.113.6")), "single");
        Check(l.Allows(IPAddress.Parse("10.200.1.1")) && !l.Allows(IPAddress.Parse("11.0.0.1")), "cidr v4");
        Check(l.Allows(IPAddress.Parse("::ffff:10.1.2.3")), "mapped v4");
        Check(l.Allows(IPAddress.Parse("2001:db8:1::1")) && !l.Allows(IPAddress.Parse("2001:db9::1")), "cidr v6");
        Check(!l.Allows(null), "null denied");
        Check(AdminIpAllowlist.TryParse("192.168.1.0/23", out var odd) && odd!.Allows(IPAddress.Parse("192.168.1.200")) && !odd.Allows(IPAddress.Parse("192.168.2.1")), "non-octet prefix");
        foreach (var bad in new[] { "abc", "1.2.3.4/33", "1.2.3.4/-1", "1.2.3.4/x", "10.0.0.1,oops", "::1/129" })
            Check(!AdminIpAllowlist.TryParse(bad, out _), "reject " + bad);
        Check(AdminIpAllowlist.IsAdminPath("/api/v1/admin/servers") && AdminIpAllowlist.IsAdminPath("/api/v1/ADMIN/x") && !AdminIpAllowlist.IsAdminPath("/api/v1/administrator") && !AdminIpAllowlist.IsAdminPath("/api/v1/tenants/a"), "paths");
        Console.WriteLine("PASS admin IP allowlist");
    }
}
