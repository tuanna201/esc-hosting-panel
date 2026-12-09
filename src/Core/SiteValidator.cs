using System.Text.RegularExpressions;
namespace Esc.Panel.Core;
public record SiteRequest(string? Name, string? Hostname, int Port);
public static class SiteValidator
{
    public static Dictionary<string, string[]> Validate(SiteRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Name is null || !Regex.IsMatch(request.Name, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,62}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            errors["name"] = ["Use 1–63 ASCII letters, numbers, hyphens or underscores; start with a letter or number."];
        if (!ValidHostname(request.Hostname)) errors["hostname"] = ["Use a DNS hostname with at least two valid ASCII labels."];
        if (request.Port is < 1 or > 65535) errors["port"] = ["Port must be between 1 and 65535."];
        return errors;
    }
    private static bool ValidHostname(string? hostname)
    {
        if (string.IsNullOrEmpty(hostname) || hostname.Length > 253) return false;
        var labels = hostname.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label) if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')) return false;
        }
        return true;
    }
}
