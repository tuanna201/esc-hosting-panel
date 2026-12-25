using System.Net;

namespace Esc.Panel.Core;

// Optional allowlist for administrator API routes. Off (null) unless ESC_PANEL_ADMIN_IP_ALLOWLIST holds at least one entry.
// Entries are comma/semicolon/space separated IPv4/IPv6 addresses or CIDR ranges. Any unparsable entry makes parsing fail,
// so a typo can never silently widen or narrow access.
public sealed class AdminIpAllowlist
{
    private readonly List<(byte[] Network, int Bits)> _entries;
    private AdminIpAllowlist(List<(byte[], int)> entries) => _entries = entries;
    public int Count => _entries.Count;

    public static bool TryParse(string? text, out AdminIpAllowlist? list)
    {
        list = null;
        if (string.IsNullOrWhiteSpace(text)) return true; // not configured: feature off
        var entries = new List<(byte[], int)>();
        foreach (var raw in text.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var slash = raw.IndexOf('/');
            var addressText = slash < 0 ? raw : raw[..slash];
            if (!IPAddress.TryParse(addressText, out var address)) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var bytes = address.GetAddressBytes();
            var max = bytes.Length * 8;
            var bits = max;
            if (slash >= 0 && (!int.TryParse(raw[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out bits) || bits < 0 || bits > max)) return false;
            entries.Add((bytes, bits));
        }
        list = new AdminIpAllowlist(entries);
        return true;
    }

    public bool Allows(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        foreach (var (network, bits) in _entries)
        {
            if (network.Length != bytes.Length) continue;
            var full = bits / 8;
            var rest = bits % 8;
            var ok = true;
            for (var i = 0; i < full && ok; i++) ok = network[i] == bytes[i];
            if (ok && rest > 0)
            {
                var mask = (byte)(0xFF << (8 - rest));
                ok = (network[full] & mask) == (bytes[full] & mask);
            }
            if (ok) return true;
        }
        return false;
    }

    // Only administrator routes are guarded; the guard is path-segment exact so "/api/v1/administrator" is not matched by accident.
    public static bool IsAdminPath(string? path) =>
        path is not null && (path.Equals("/api/v1/admin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/api/v1/admin/", StringComparison.OrdinalIgnoreCase));
}
