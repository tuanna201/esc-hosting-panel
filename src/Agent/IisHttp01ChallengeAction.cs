using System.Net;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class IisHttp01ChallengeAction
{
    internal static async Task PlaceAndVerifyAsync(Guid siteId, string privateRoot, string documentRoot, string hostname, string challengeToken, string keyAuthorization, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("ACME staging gate is disabled.");
        if (siteId == Guid.Empty || SiteValidator.Validate(new SiteRequest("acme", hostname, 80)).Count != 0 ||
            !ValidToken(challengeToken) || !ValidKeyAuthorization(keyAuthorization))
            throw new ArgumentException("Invalid ACME challenge.");
        var contentRoot = ValidateSite(siteId, privateRoot, documentRoot, hostname);
        var wellKnown = Path.Combine(contentRoot, ".well-known");
        var challengeDir = Path.Combine(wellKnown, "acme-challenge");
        EnsureDirectory(wellKnown);
        EnsureDirectory(challengeDir);
        var file = Path.Combine(challengeDir, challengeToken);
        if (File.Exists(file))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 || await File.ReadAllTextAsync(file, token) != keyAuthorization)
                throw new InvalidOperationException("Existing ACME challenge differs.");
        }
        else
        {
            await File.WriteAllTextAsync(file, keyAuthorization, new System.Text.UTF8Encoding(false), token);
        }

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4096 };
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("http://127.0.0.1/.well-known/acme-challenge/" + challengeToken));
        request.Headers.Host = hostname;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > 4096 ||
            await response.Content.ReadAsStringAsync(token) != keyAuthorization)
            throw new InvalidOperationException("ACME HTTP-01 local verification failed.");
    }

    internal static void Cleanup(Guid siteId, string privateRoot, string documentRoot, string hostname, string challengeToken, string keyAuthorization)
    {
        if (!ValidToken(challengeToken) || !ValidKeyAuthorization(keyAuthorization)) return;
        var contentRoot = ValidateSite(siteId, privateRoot, documentRoot, hostname);
        var file = Path.Combine(contentRoot, ".well-known", "acme-challenge", challengeToken);
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return;
        if (File.ReadAllText(file) != keyAuthorization) return;
        File.Delete(file);
        TryDeleteEmpty(Path.GetDirectoryName(file)!);
        TryDeleteEmpty(Path.Combine(contentRoot, ".well-known"));
    }

    private static string ValidateSite(Guid siteId, string privateRoot, string documentRoot, string hostname)
    {
        if (!Path.IsPathFullyQualified(privateRoot)) throw new InvalidOperationException("Absolute private root required.");
        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var contentRoot = ResolveDocumentRoot(siteRoot, documentRoot);
        using var manager = new ServerManager();
        var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        if (site.State != ObjectState.Started || site.ServerAutoStart || site.Applications.Count != 1)
            throw new InvalidOperationException("HTTP-01 requires the managed website to be started.");
        var app = site.Applications["/"] ?? throw new InvalidOperationException("Root application is missing.");
        var virtualDirectory = app.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory is missing.");
        if (!string.Equals(app.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(virtualDirectory.PhysicalPath), contentRoot, StringComparison.OrdinalIgnoreCase) ||
            !site.Bindings.Any(b => string.Equals(b.Protocol, "http", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.BindingInformation, "*:80:" + hostname, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Managed IIS binding or document root differs.");
        return contentRoot;
    }

    private static string ResolveDocumentRoot(string siteRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 240 || Path.IsPathRooted(relative)) throw new InvalidOperationException("Invalid document root.");
        var normalized = relative.Replace('\\', '/');
        var parts = normalized == "." ? Array.Empty<string>() : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 8 || parts.Any(p => p is "." or ".." || p.Length is < 1 or > 63 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new InvalidOperationException("Invalid document root.");
        var root = Path.GetFullPath(siteRoot);
        var path = Path.GetFullPath(parts.Aggregate(root, Path.Combine));
        if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Document root escapes site boundary.");
        var info = new DirectoryInfo(path);
        if (!info.Exists) throw new InvalidOperationException("Document root is missing.");
        for (var item = info; item is not null && item.FullName.Length >= root.Length; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point in document root.");
        return path;
    }

    private static void EnsureDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("ACME challenge directory is a reparse point.");
            return;
        }
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("ACME challenge directory is invalid.");
    }

    private static bool ValidToken(string value) => value is { Length: >= 8 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool ValidKeyAuthorization(string value) => value is { Length: >= 16 and <= 1024 } && !value.Any(char.IsControl);
    private static void TryDeleteEmpty(string path) { try { if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path); } catch { } }
}
