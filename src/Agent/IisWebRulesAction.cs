using System.Text.RegularExpressions;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class IisWebRulesAction
{
    internal sealed record Rule(Guid RuleId, string Kind, string SourcePath, string TargetValue, int? StatusCode);

    internal static void Apply(Guid siteId, string privateRoot, string documentRoot, IReadOnlyList<Rule> rules)
    {
        if (Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Disposable VM acknowledgement required.");
        if (siteId == Guid.Empty || rules is null || rules.Count > 200) throw new ArgumentException("Invalid web rules.");

        var siteName = IisPoolCreateStep.PoolName(siteId);
        var contentRoot = ResolveManagedRoot(siteId, privateRoot, documentRoot);
        using var manager = new ServerManager();
        var site = manager.Sites[siteName] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        var app = site.Applications["/"] ?? throw new InvalidOperationException("Root application is missing.");
        var vdir = app.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory is missing.");
        if (!string.Equals(app.ApplicationPoolName, siteName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(vdir.PhysicalPath), contentRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Managed site ownership differs.");

        var configuration = manager.GetApplicationHostConfiguration();
        ApplyRedirects(configuration, siteName, rules.Where(r => r.Kind == "redirect").ToArray());
        ApplyErrors(configuration, siteName, contentRoot, rules.Where(r => r.Kind == "errorPage").ToArray());
        manager.CommitChanges();

        using var verify = new ServerManager();
        var verifyConfig = verify.GetApplicationHostConfiguration();
        VerifyRedirects(verifyConfig, siteName, rules.Where(r => r.Kind == "redirect").ToArray());
        VerifyErrors(verifyConfig, siteName, rules.Where(r => r.Kind == "errorPage").ToArray());
    }

    private static void ApplyRedirects(Configuration configuration, string siteName, IReadOnlyList<Rule> rules)
    {
        Microsoft.Web.Administration.ConfigurationSection section;
        try { section = configuration.GetSection("system.webServer/rewrite/rules", siteName); }
        catch (Exception ex) { throw new InvalidOperationException("IIS URL Rewrite module is unavailable.", ex); }
        var collection = section.GetCollection();
        for (var i = collection.Count - 1; i >= 0; i--)
            if ((collection[i]["name"] as string)?.StartsWith("ESC-Redirect-", StringComparison.Ordinal) == true)
                collection.RemoveAt(i);

        foreach (var rule in rules)
        {
            if (rule.StatusCode is not (301 or 302 or 307) || !ValidWebPath(rule.SourcePath) || !ValidRedirectTarget(rule.TargetValue))
                throw new ArgumentException("Invalid redirect rule.");
            var item = collection.CreateElement("rule");
            item["name"] = "ESC-Redirect-" + rule.RuleId.ToString("N");
            item["stopProcessing"] = true;
            var match = item.GetChildElement("match");
            var path = rule.SourcePath == "/" ? "" : rule.SourcePath.TrimStart('/');
            match["url"] = "^" + Regex.Escape(path) + "$";
            var action = item.GetChildElement("action");
            action["type"] = "Redirect";
            action["url"] = rule.TargetValue;
            action["appendQueryString"] = false;
            action["redirectType"] = rule.StatusCode switch { 301 => "Permanent", 302 => "Found", _ => "Temporary" };
            collection.Add(item);
        }
    }

    private static void ApplyErrors(Configuration configuration, string siteName, string contentRoot, IReadOnlyList<Rule> rules)
    {
        var section = configuration.GetSection("system.webServer/httpErrors", siteName);
        section["existingResponse"] = "Replace";
        var collection = section.GetCollection();
        foreach (var rule in rules)
        {
            if (rule.StatusCode is not int statusCode || statusCode is < 400 or > 599 || !ValidRelativePath(rule.TargetValue))
                throw new ArgumentException("Invalid custom error rule.");
            var file = ResolveFile(contentRoot, rule.TargetValue);
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Custom error file is missing or unsafe.");
            for (var i = collection.Count - 1; i >= 0; i--)
            {
                var status = Convert.ToInt32(collection[i]["statusCode"]);
                var sub = Convert.ToInt32(collection[i]["subStatusCode"]);
                if (status == statusCode && sub == -1) collection.RemoveAt(i);
            }
            var item = collection.CreateElement("error");
            item["statusCode"] = statusCode;
            item["subStatusCode"] = -1;
            item["path"] = file;
            item["responseMode"] = "File";
            collection.Add(item);
        }
    }

    private static void VerifyRedirects(Configuration configuration, string siteName, IReadOnlyList<Rule> rules)
    {
        var collection = configuration.GetSection("system.webServer/rewrite/rules", siteName).GetCollection();
        var names = collection.Cast<ConfigurationElement>()
            .Select(x => x["name"] as string)
            .Where(x => x?.StartsWith("ESC-Redirect-", StringComparison.Ordinal) == true)
            .ToHashSet(StringComparer.Ordinal);
        var expected = rules.Select(r => "ESC-Redirect-" + r.RuleId.ToString("N")).ToHashSet(StringComparer.Ordinal);
        if (!names.SetEquals(expected)) throw new InvalidOperationException("Redirect rule verification failed.");
    }

    private static void VerifyErrors(Configuration configuration, string siteName, IReadOnlyList<Rule> rules)
    {
        var collection = configuration.GetSection("system.webServer/httpErrors", siteName).GetCollection();
        foreach (var rule in rules)
        {
            if (!collection.Cast<ConfigurationElement>().Any(x =>
                Convert.ToInt32(x["statusCode"]) == rule.StatusCode &&
                Convert.ToInt32(x["subStatusCode"]) == -1 &&
                string.Equals(x["responseMode"] as string, "File", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Custom error page verification failed.");
        }
    }

    private static string ResolveManagedRoot(Guid siteId, string privateRoot, string documentRoot)
    {
        if (!Path.IsPathFullyQualified(privateRoot)) throw new InvalidOperationException("Absolute private root required.");
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), IisPoolCreateStep.PoolName(siteId));
        return ResolveFile(siteRoot, documentRoot);
    }

    private static string ResolveFile(string root, string relative)
    {
        if (!ValidRelativePath(relative)) throw new ArgumentException("Invalid relative path.");
        var basePath = Path.GetFullPath(root);
        var parts = relative == "." ? Array.Empty<string>() : relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var target = Path.GetFullPath(parts.Aggregate(basePath, Path.Combine));
        if (!string.Equals(target, basePath, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path escapes site boundary.");
        for (var current = new DirectoryInfo(Directory.Exists(target) ? target : Path.GetDirectoryName(target)!);
             current is not null && current.FullName.Length >= basePath.Length; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Reparse point in managed path.");
        return target;
    }

    private static bool ValidRelativePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || Path.IsPathRooted(value) || value.Contains('\\') || value.Contains(':')) return false;
        if (value == ".") return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is >= 1 and <= 32 && parts.All(p => p is not ("." or "..") && p.Length <= 128 && !p.Any(char.IsControl));
    }
    private static bool ValidWebPath(string? value) => value is { Length: >= 1 and <= 256 } && value[0] == '/' && !value.Contains('\\') && !value.Contains("..", StringComparison.Ordinal);
    private static bool ValidRedirectTarget(string? value) => value is { Length: >= 1 and <= 2048 } &&
        (value[0] == '/' || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
}
