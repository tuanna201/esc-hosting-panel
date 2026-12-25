using System.Net;
using Esc.Panel.Core;

internal static class DnsCheckTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL dns-check " + name); }
    public static void Run()
    {
        foreach (var good in new[] { "example.com", "a.b.example.vn", "xn--bcher-kva.example", "WWW.Esc.vn" }) Check(DnsCheck.IsValidHostname(good), "accept " + good);
        foreach (var bad in new[] { null, "", "localhost", "1.2.3.4", "::1", "-a.com", "a-.com", "a..com", "*.example.com", "example.com.", "a b.com", "exa_mple.com", "a.123", new string('a', 64) + ".com", "http://x.com", "x.com/path" })
            Check(!DnsCheck.IsValidHostname(bad), "reject " + (bad ?? "null"));
        var exp = DnsCheck.ParseExpected("203.0.113.5, bad ;2001:db8::1 203.0.113.5");
        Check(exp.Count == 2, "parse expected dedup/skip bad");
        Func<string, IPAddress> ip = IPAddress.Parse;
        Check(DnsCheck.Evaluate(Array.Empty<IPAddress>(), exp) == DnsCheck.Unresolved, "unresolved");
        Check(DnsCheck.Evaluate(new[] { ip("203.0.113.5") }, exp) == DnsCheck.Match, "match");
        Check(DnsCheck.Evaluate(new[] { ip("::ffff:203.0.113.5") }, exp) == DnsCheck.Match, "mapped match");
        Check(DnsCheck.Evaluate(new[] { ip("198.51.100.1") }, exp) == DnsCheck.Mismatch, "mismatch");
        Check(DnsCheck.Evaluate(new[] { ip("198.51.100.1") }, Array.Empty<IPAddress>()) == DnsCheck.NoExpected, "no expected");
        Console.WriteLine("PASS dns check");
    }
}
