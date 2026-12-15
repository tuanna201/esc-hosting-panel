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
        var config = Path.Combine(challengeDir, "web.config");
        var createdChallenge = false;
        var createdConfig = false;
        try
        {
            if (File.Exists(file))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                    await File.ReadAllTextAsync(file, token) != keyAuthorization)
                    throw new InvalidOperationException("Existing ACME challenge differs.");
            }
            else
            {
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                createdChallenge = true;
                output.Write(System.Text.Encoding.ASCII.GetBytes(keyAuthorization));
            }

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4096 };
            var result = await ReadChallengeAsync(http, hostname, challengeToken, keyAuthorization, token);
            if (result.Status == HttpStatusCode.NotFound && !File.Exists(config) &&
                Directory.EnumerateFileSystemEntries(challengeDir).All(path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase)))
            {
                using (var output = new FileStream(config, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    createdConfig = true;
                    output.Write(System.Text.Encoding.ASCII.GetBytes(ExtensionlessConfiguration));
                }
                result = await ReadChallengeAsync(http, hostname, challengeToken, keyAuthorization, token);
            }

            if (!result.Matches)
                throw new InvalidOperationException("ACME HTTP-01 local verification failed.");
        }
        catch
        {
            if (createdChallenge) DeleteIfMatches(file, keyAuthorization);
            if (createdConfig && Directory.EnumerateFileSystemEntries(challengeDir)
                .All(path => string.Equals(path, config, StringComparison.OrdinalIgnoreCase)))
                DeleteIfMatches(config, ExtensionlessConfiguration);
            throw;
        }
    }

    private const string ExtensionlessConfiguration = """
        <!-- ESC Hosting Panel ACME HTTP-01 -->
        <configuration><system.webServer><staticContent><mimeMap fileExtension="." mimeType="text/plain" /></staticContent></system.webServer></configuration>
        """;

    private static async Task<(HttpStatusCode Status, bool Matches)> ReadChallengeAsync(HttpClient http, string hostname,
        string challengeToken, string keyAuthorization, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("http://127.0.0.1/.well-known/acme-challenge/" + challengeToken));
        request.Headers.Host = hostname;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, false);
        var expected = System.Text.Encoding.ASCII.GetBytes(keyAuthorization);
        var actual = new byte[expected.Length + 1];
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var count = await body.ReadAtLeastAsync(actual, actual.Length, throwOnEndOfStream: false, cancellationToken: timeout.Token);
        return (response.StatusCode, count == expected.Length && actual.AsSpan(0, count).SequenceEqual(expected));
    }

    private static void DeleteIfMatches(string path, string content)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
            new FileInfo(path).Length <= 4096 && File.ReadAllText(path) == content)
            File.Delete(path);
    }

    internal static void Cleanup(Guid siteId, string privateRoot, string documentRoot, string hostname, string challengeToken, string keyAuthorization)
    {
        if (!ValidToken(challengeToken) || !ValidKeyAuthorization(keyAuthorization)) return;
        var contentRoot = ValidateSite(siteId, privateRoot, documentRoot, hostname);
        var wellKnown = Path.Combine(contentRoot, ".well-known");
        var challengeDir = Path.Combine(wellKnown, "acme-challenge");
        if (!IsRegularDirectory(wellKnown) || !IsRegularDirectory(challengeDir)) return;
        DeleteIfMatches(Path.Combine(challengeDir, challengeToken), keyAuthorization);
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
    private static bool ValidKeyAuthorization(string value) => value is { Length: >= 16 and <= 1024 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool IsRegularDirectory(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
}
