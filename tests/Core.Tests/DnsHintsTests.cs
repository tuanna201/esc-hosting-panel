using System.Net;
using Esc.Panel.Core;

internal static class DnsHintsTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL dns-hints " + name); }
    public static void Run()
    {
        var v4 = IPAddress.Parse("203.0.113.10"); var v6 = IPAddress.Parse("2001:db8::10");
        var apex = DnsHints.For("Example.COM", [v6, v4]);
        Check(apex.Select(h => h.Type + " " + h.Name + " " + h.Value).SequenceEqual(["A example.com 203.0.113.10", "AAAA example.com 2001:db8::10", "CNAME www.example.com example.com"]), "apex gets A, AAAA and a www CNAME");
        var sub = DnsHints.For("shop.example.com", [v4]);
        Check(sub.Count == 1 && sub[0].Type == "A", "subdomain gets only an A record");
        Check(DnsHints.For("www.example.com", [v4]).Count == 1, "www host gets no extra www");
        Check(DnsHints.For("example.com", []) is [{ Type: "CNAME" }], "no servers configured: only the www CNAME, no exception");
        Check(DnsHints.For("not a host", [v4]).Count == 0 && DnsHints.For("1.2.3.4", [v4]).Count == 0 && DnsHints.For("*.example.com", [v4]).Count == 0, "invalid hostnames give nothing");
        Check(DnsHints.For("b.example.com", [IPAddress.Parse("203.0.113.20"), v4]).Select(h => h.Value).SequenceEqual(["203.0.113.10", "203.0.113.20"]), "stable ordering");
        Console.WriteLine("PASS dns record hints");
    }
}
