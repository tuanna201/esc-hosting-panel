using System.Text.Json;
using Esc.Panel.Core;
using Microsoft.Web.Administration;
using System.Security.Principal;

namespace Esc.Panel.Agent;

internal static class ManagedFileAction
{
    internal sealed record Result(bool Success, byte[]? Payload, string? ErrorCode);

    // A large upload that the panel staged for streaming: size and SHA-256 are announced up front and re-proven while copying.
    internal sealed record StagedUpload(long SizeBytes, string Sha256, Func<CancellationToken, Task<Stream>> OpenAsync);

    internal static async Task<Result> ExecuteAsync(Guid siteId, string privateRoot, string documentRoot, string kind,
        string relativePath, string? destinationPath, byte[]? content, CancellationToken token, StagedUpload? staged = null)
    {
        AgentExecutionPolicy.Require("ESC_IIS_LAB_CONFIRM", "File Manager");
        if (relativePath == "." && kind != "list" || destinationPath == ".")
            throw new ArgumentException("Document root is list-only.");
        if (siteId == Guid.Empty || (kind is not ("list" or "read" or "write" or "delete" or "mkdir" or "rename") &&
            !FileOperationLimits.IsExtended(kind)))
            throw new ArgumentException("Unsupported file operation.");

        var root = ResolveManagedDocumentRoot(siteId, privateRoot, documentRoot);
        var path = Resolve(root, relativePath, allowMissingLeaf: kind is "write" or "mkdir" or "upload");
        string? destination = null;
        if (kind is "rename" or "copy" or "compress" or "extract")
            destination = Resolve(root, destinationPath ?? throw new ArgumentException("Destination required."), allowMissingLeaf: true);

        token.ThrowIfCancellationRequested();
        try
        {
            if (FileOperationLimits.IsExtended(kind))
            {
                switch (kind)
                {
                    case "upload":
                        if (staged is not null)
                        {
                            if (content is not null || staged.SizeBytes is < 1 or > FileOperationLimits.UploadBytes)
                                throw new InvalidDataException("Invalid upload content.");
                            await ManagedFileArchive.UploadStreamAsync(path, staged, token);
                            break;
                        }
                        if (content is null || content.Length > FileOperationLimits.TransferBytes)
                            throw new InvalidDataException("Invalid upload content.");
                        await ManagedFileArchive.UploadAsync(path, content, token);
                        break;
                    case "copy":
                        await ManagedFileArchive.CopyAsync(path, destination!, token);
                        break;
                    case "compress":
                        if (!destination!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Destination must be a ZIP file.");
                        await ManagedFileArchive.CompressAsync(path, destination, token);
                        break;
                    case "extract":
                        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Source must be a ZIP file.");
                        await ManagedFileArchive.ExtractAsync(path, destination!, token);
                        break;
                }
                return new(true, null, null);
            }
            return kind switch
            {
                "list" => new(true, List(path), null),
                "read" => new(true, await ReadAsync(path, token), null),
                "write" => new(await WriteAsync(path, content, token), null, null),
                "delete" => new(Delete(path), null, null),
                "mkdir" => new(Mkdir(path), null, null),
                "rename" => new(Rename(path, destination!), null, null),
                _ => new(false, null, "unsupported")
            };
        }
        catch (FileNotFoundException) { return new(false, null, "not-found"); }
        catch (DirectoryNotFoundException) { return new(false, null, "not-found"); }
        catch (InvalidDataException) { return new(false, null, "unsafe-file-or-archive"); }
        catch (IOException) { return new(false, null, "io-conflict"); }
        catch (UnauthorizedAccessException) { return new(false, null, "access-denied"); }
    }

    private static byte[] List(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists) throw new DirectoryNotFoundException();
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        var items = directory.EnumerateFileSystemInfos()
            .Take(501)
            .Select(x => {
                if ((x.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
                return new {
                    name = x.Name,
                    type = (x.Attributes & FileAttributes.Directory) != 0 ? "directory" : "file",
                    size = x is FileInfo file ? file.Length : 0L,
                    modifiedUtc = x.LastWriteTimeUtc
                };
            }).ToArray();
        if (items.Length > 500) throw new IOException("Directory listing exceeds limit.");
        return JsonSerializer.SerializeToUtf8Bytes(items);
    }

    private static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException();
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > FileOperationLimits.TransferBytes) throw new UnauthorizedAccessException();
        return await File.ReadAllBytesAsync(file.FullName, token);
    }

    private static async Task<bool> WriteAsync(string path, byte[]? content, CancellationToken token)
    {
        if (content is null || content.Length > FileOperationLimits.TransferBytes) throw new ArgumentException("Invalid file content.");
        var parent = Directory.GetParent(path) ?? throw new UnauthorizedAccessException();
        EnsureExistingDirectory(parent);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        if (Directory.Exists(path)) throw new IOException("Target is a directory.");
        var temp = Path.Combine(parent.FullName, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, content, token);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        finally { if (File.Exists(temp)) try { File.Delete(temp); } catch { } }
    }

    private static bool Delete(string path)
    {
        if (File.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
            File.Delete(path);
            return true;
        }
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
            if (directory.EnumerateFileSystemInfos().Any()) throw new IOException("Directory is not empty.");
            directory.Delete();
            return true;
        }
        throw new FileNotFoundException();
    }

    private static bool Mkdir(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("Target exists.");
        var parent = Directory.GetParent(path) ?? throw new UnauthorizedAccessException();
        EnsureExistingDirectory(parent);
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        return true;
    }

    private static bool Rename(string source, string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Destination exists.");
        var parent = Directory.GetParent(destination) ?? throw new UnauthorizedAccessException();
        EnsureExistingDirectory(parent);
        if (File.Exists(source))
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
            File.Move(source, destination);
            return true;
        }
        if (Directory.Exists(source))
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
            Directory.Move(source, destination);
            return true;
        }
        throw new FileNotFoundException();
    }

    internal static string ResolveManagedDocumentRoot(Guid siteId, string privateRoot, string documentRoot)
    {
        if (!Path.IsPathFullyQualified(privateRoot)) throw new InvalidOperationException("Absolute private root required.");
        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var root = Resolve(siteRoot, documentRoot, allowMissingLeaf: false);
        using var manager = new ServerManager();
        var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        var app = site.Applications["/"] ?? throw new InvalidOperationException("Root application missing.");
        var virtualDirectory = app.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory missing.");
        if (!string.Equals(app.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(virtualDirectory.PhysicalPath), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Managed document root differs.");
        var appSid = (SecurityIdentifier)new NTAccount("IIS AppPool", name).Translate(typeof(SecurityIdentifier));
        IisSiteCreateStep.VerifyAcl(new DirectoryInfo(siteRoot), appSid);
        EnsureExistingDirectory(new DirectoryInfo(root));
        return root;
    }

    private static string Resolve(string root, string relative, bool allowMissingLeaf)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 512 || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':'))
            throw new ArgumentException("Invalid relative path.");
        var parts = relative == "." ? Array.Empty<string>() : relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 32 || parts.Any(p => !FileOperationLimits.IsSafeSegment(p)))
            throw new ArgumentException("Invalid relative path.");
        var basePath = Path.GetFullPath(root);
        var target = Path.GetFullPath(parts.Aggregate(basePath, Path.Combine));
        if (!string.Equals(target, basePath, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        var current = new DirectoryInfo(basePath);
        EnsureExistingDirectory(current);
        for (var i = 0; i < parts.Length - (allowMissingLeaf ? 1 : 0); i++)
        {
            current = new DirectoryInfo(Path.Combine(current.FullName, parts[i]));
            if (current.Exists) EnsureExistingDirectory(current);
            else if (i < parts.Length - 1) throw new DirectoryNotFoundException();
        }
        if (!allowMissingLeaf && File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException();
        return target;
    }

    private static void EnsureExistingDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists) throw new DirectoryNotFoundException();
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
    }
}
