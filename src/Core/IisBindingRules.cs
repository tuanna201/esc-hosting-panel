namespace Esc.Panel.Core;
public static class IisBindingRules
{
    public static bool Conflicts(string? protocol, string? existingBinding, int requestedPort, string? requestedHost)
    {
        if (protocol is null) return true;
        if (string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase) || string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase))
            return Conflicts(existingBinding, requestedPort, requestedHost);
        if (new[] { "net.tcp", "net.pipe", "net.msmq", "msmq.formatname" }.Contains(protocol, StringComparer.OrdinalIgnoreCase)) return false;
        return true;
    }
    // Fail closed on malformed binding information. Existing blank host is treated as a wildcard.
    public static bool Conflicts(string? existingBinding, int requestedPort, string? requestedHost)
    {
        if (requestedPort is < 1 or > 65535 || string.IsNullOrEmpty(requestedHost) || string.IsNullOrEmpty(existingBinding)) return true;
        var last = existingBinding.LastIndexOf(':');
        var previous = last > 0 ? existingBinding.LastIndexOf(':', last - 1) : -1;
        if (previous < 0 || !int.TryParse(existingBinding.AsSpan(previous + 1, last - previous - 1), out var port) || port is < 1 or > 65535) return true;
        var host = existingBinding[(last + 1)..];
        if (port != requestedPort) return false;
        if (host.Length == 0 || host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))) return true;
        return string.Equals(host.TrimEnd('.'), requestedHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }
}
