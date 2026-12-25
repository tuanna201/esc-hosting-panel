namespace Esc.Panel.Core;

public static class PublicPanelSignIn
{
    public static bool IsHost(string host) => host.Length is > 0 and <= 253 && host.Contains('.') &&
        Uri.CheckHostName(host) == UriHostNameType.Dns;

    public static bool Allows(string configuredHost, bool https, string host, int? port, string method, string? path)
    {
        if (!https || (port is not null && port != 443) ||
            !string.Equals(configuredHost, host, StringComparison.OrdinalIgnoreCase) || path is null)
            return false;

        if (method == "POST")
            return path is "/api/v1/auth/login" or "/api/v1/auth/logout" or "/api/v1/auth/reset-password" or "/api/v1/auth/change-password" or "/api/v1/auth/forgot-password" or "/api/v1/auth/reset-password/check" or "/api/v1/auth/reset-password/confirm" or "/api/v1/auth/session/extend" or "/api/v1/auth/device/resume" or LoginAsPolicy.StartPath or LoginAsPolicy.StopPath;
        if (method == "DELETE" && path.StartsWith("/api/v1/auth/sessions/", StringComparison.Ordinal))
            return Guid.TryParseExact(path["/api/v1/auth/sessions/".Length..], "D", out _);
        if (method == "DELETE" && path.StartsWith("/api/v1/auth/devices/", StringComparison.Ordinal))
            return Guid.TryParseExact(path["/api/v1/auth/devices/".Length..], "D", out _);
        if (method == "GET" && path is ("/api/v1/auth/me" or "/api/v1/auth/sessions" or "/api/v1/auth/devices"))
            return true;
        if (method is not ("GET" or "HEAD")) return false;
        if (path is "/" or "/index.html") return true;
        if (!path.StartsWith("/assets/", StringComparison.Ordinal)) return false;

        var file = path["/assets/".Length..];
        return file.Length is > 3 and <= 180 && !file.Contains("..", StringComparison.Ordinal) &&
            (file.EndsWith(".js", StringComparison.Ordinal) || file.EndsWith(".css", StringComparison.Ordinal)) &&
            file.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    }
}
