using System.Net;
using System.Net.Sockets;

namespace Esc.Panel.Core;

public sealed record DnsHint(string Type, string Name, string Value, string Note);

// Records a customer should create at their DNS provider (DNS stays external; the panel writes nothing). Pure.
public static class DnsHints
{
    // hostname = the website's primary domain; servers = public addresses of the hosting servers (ESC_PANEL_DNS_EXPECTED_IPS).
    public static IReadOnlyList<DnsHint> For(string hostname, IReadOnlyCollection<IPAddress> servers)
    {
        var list = new List<DnsHint>();
        if (!DnsCheck.IsValidHostname(hostname)) return list;
        var host = hostname.ToLowerInvariant();
        foreach (var ip in servers.Where(i => i.AddressFamily == AddressFamily.InterNetwork).OrderBy(i => i.ToString(), StringComparer.Ordinal))
            list.Add(new("A", host, ip.ToString(), "web"));
        foreach (var ip in servers.Where(i => i.AddressFamily == AddressFamily.InterNetworkV6).OrderBy(i => i.ToString(), StringComparer.Ordinal))
            list.Add(new("AAAA", host, ip.ToString(), "web"));
        // "www" for a bare domain only (two labels, or three with a common second-level suffix is NOT guessed: keep it simple and safe).
        if (!host.StartsWith("www.", StringComparison.Ordinal) && host.Split('.').Length == 2)
            list.Add(new("CNAME", "www." + host, host, "www"));
        return list;
    }
}
