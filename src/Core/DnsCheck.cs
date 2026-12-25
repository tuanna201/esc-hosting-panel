using System.Net;
using System.Text.RegularExpressions;

namespace Esc.Panel.Core;

// Read-only DNS diagnostics for one hostname. Nothing here writes DNS; the panel only resolves A/AAAA and compares
// the answer with the public addresses of the hosting servers (ESC_PANEL_DNS_EXPECTED_IPS, optional).
public static class DnsCheck
{
    public const string Unresolved = "unresolved", Match = "match", Mismatch = "mismatch", NoExpected = "resolved-unchecked";
    private static readonly Regex Label = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);

    // Real hostnames only: 2+ labels, ASCII letters/digits/hyphens (punycode for IDN), no IP literals, no trailing dot, no wildcard.
    public static bool IsValidHostname(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253 || IPAddress.TryParse(host, out _)) return false;
        var labels = host.ToLowerInvariant().Split('.');
        return labels.Length >= 2 && labels.All(l => Label.IsMatch(l)) && !labels[^1].All(char.IsDigit);
    }

    public static IReadOnlyList<IPAddress> ParseExpected(string? text) =>
        (text ?? "").Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => IPAddress.TryParse(x, out var ip) ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip) : null)
            .OfType<IPAddress>().Distinct().ToList();

    public static string Evaluate(IReadOnlyCollection<IPAddress> resolved, IReadOnlyCollection<IPAddress> expected)
    {
        if (resolved.Count == 0) return Unresolved;
        if (expected.Count == 0) return NoExpected;
        return resolved.Any(r => expected.Contains(r.IsIPv4MappedToIPv6 ? r.MapToIPv4() : r)) ? Match : Mismatch;
    }
}
