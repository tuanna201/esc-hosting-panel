namespace Esc.Panel.Core;

public static class PublicHealthEndpoint
{
    public static bool Allows(string? configuredHost, bool https, string requestHost, int? port, string method, string? path)
    {
        return https && (port is null or 443) &&
            configuredHost is { Length: > 0 and <= 253 } &&
            configuredHost.Contains('.') && Uri.CheckHostName(configuredHost) == UriHostNameType.Dns &&
            string.Equals(configuredHost, requestHost, StringComparison.OrdinalIgnoreCase) &&
            method == "GET" && path == "/api/v1/health";
    }
}
