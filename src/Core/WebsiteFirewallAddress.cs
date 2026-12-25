using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Esc.Panel.Core;

public static class WebsiteFirewallAddress
{
    public static string Local(string? value) => Literal(value).ToString();

    public static string Remote(string? value, string local)
    {
        var segments = value?.Split('/');
        if (segments is null || segments.Length > 2)
            throw new ArgumentException("A source IP address or CIDR network is required.");

        var address = Literal(segments[0]);
        if (address.AddressFamily != Literal(local).AddressFamily)
            throw new ArgumentException("The website and source must use the same IP address family.");

        var bytes = address.GetAddressBytes();
        var size = 8 * bytes.Length;
        if (segments.Length == 1) return address.ToString();
        if (!int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) ||
            prefix < 1 || prefix > size)
            throw new ArgumentException("Invalid CIDR prefix.");
        if (prefix == size) return address.ToString();

        for (var bit = prefix; bit < size; bit++)
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));

        var network = Literal(new IPAddress(bytes).ToString());
        return network + "/" + prefix.ToString(CultureInfo.InvariantCulture);
    }

    private static IPAddress Literal(string? value)
    {
        if (value is not { Length: > 0 and <= 45 } ||
            value.Any(c => !char.IsAsciiHexDigit(c) && c is not (':' or '.')) ||
            !IPAddress.TryParse(value, out var address) ||
            (address.AddressFamily == AddressFamily.InterNetwork && value != address.ToString()) ||
            address.IsIPv4MappedToIPv6 || IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("Expected a literal, non-loopback IP address.");

        return address;
    }
}
