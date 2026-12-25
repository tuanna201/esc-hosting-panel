using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

// Read-only IIS access log reader for one managed website (customer "Nhật ký"). The log folder comes from the site's own
// IIS configuration (<log directory>\W3SVC<site id>); the customer only names a file inside it. Nothing is followed through
// reparse points and nothing outside that single folder is opened.
internal static class WebLogAction
{
    // Relaxed escaping keeps '&', '+' and '<' in URLs at one byte each, so a 128 KiB chunk always fits the 1 MiB result limit.
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static ManagedFileAction.Result Execute(Guid siteId, string kind, string relativePath, string? range)
    {
        AgentExecutionPolicy.Require("ESC_IIS_LAB_CONFIRM", "Website logs");
        if (siteId == Guid.Empty || !WebLogs.IsLogKind(kind)) throw new ArgumentException("Unsupported log operation.");
        var folder = ResolveLogFolder(siteId);
        try
        {
            if (kind == WebLogs.ListKind) return new(true, List(folder), null);
            if (!WebLogs.IsValidFileName(relativePath) || !WebLogs.TryParseRange(range ?? "tail", out var backward, out var offset))
                return new(false, null, "invalid-log-request");
            return new(true, Read(folder, relativePath, backward, offset), null);
        }
        catch (FileNotFoundException) { return new(false, null, "not-found"); }
        catch (DirectoryNotFoundException) { return new(false, null, "not-found"); }
        catch (UnauthorizedAccessException) { return new(false, null, "access-denied"); }
        catch (IOException) { return new(false, null, "io-conflict"); }
    }

    private static DirectoryInfo ResolveLogFolder(Guid siteId)
    {
        string logDirectory; long numericSiteId;
        using (var manager = new ServerManager())
        {
            var site = manager.Sites[IisPoolCreateStep.PoolName(siteId)] ?? throw new InvalidOperationException("Managed IIS site is missing.");
            numericSiteId = site.Id;
            logDirectory = Environment.ExpandEnvironmentVariables(site.LogFile.Directory ?? "");
        }
        if (string.IsNullOrWhiteSpace(logDirectory) || !Path.IsPathFullyQualified(logDirectory))
            throw new InvalidOperationException("IIS log directory is unavailable.");
        return new DirectoryInfo(Path.Combine(Path.GetFullPath(logDirectory), "W3SVC" + numericSiteId.ToString(CultureInfo.InvariantCulture)));
    }

    private static byte[] List(DirectoryInfo folder)
    {
        if (!folder.Exists) return JsonSerializer.SerializeToUtf8Bytes(Array.Empty<object>());
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        var files = folder.EnumerateFiles("*.log", SearchOption.TopDirectoryOnly)
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && WebLogs.IsValidFileName(f.Name))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Take(WebLogs.MaxFiles)
            .Select(f => new { name = f.Name, size = f.Length, modifiedUtc = f.LastWriteTimeUtc })
            .ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(files);
    }

    private static byte[] Read(DirectoryInfo folder, string name, bool backward, long offset)
    {
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new DirectoryNotFoundException();
        var path = Path.GetFullPath(Path.Combine(folder.FullName, name));
        if (!string.Equals(Path.GetDirectoryName(path), folder.FullName.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException();
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        // IIS keeps today's log open for writing, so share read/write/delete.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var chunk = WebLogs.ReadChunk(stream, backward, offset);
        return JsonSerializer.SerializeToUtf8Bytes(new { name, size = chunk.Size, start = chunk.Start, end = chunk.End, hasOlder = chunk.HasOlder, hasNewer = chunk.HasNewer, text = chunk.Text }, JsonOptions);
    }
}
