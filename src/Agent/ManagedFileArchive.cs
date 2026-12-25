using System.IO.Compression;
using Esc.Panel.Core;

namespace Esc.Panel.Agent;

internal static class ManagedFileArchive
{
    private const int MaxEntries = 500;
    private const int MaxDepth = 32;

    internal static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        var sourceDirectory = IsDirectory(source);
        if (sourceDirectory && destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot copy a directory into itself.");

        if (!sourceDirectory)
        {
            await PublishFileAsync(destination, async temp =>
            {
                await using var output = CreateFile(temp);
                await CopyFileAsync(source, output, FileOperationLimits.TreeBytes, token);
            });
            return;
        }

        await PublishDirectoryAsync(destination, async temp =>
        {
            long remaining = FileOperationLimits.TreeBytes;
            foreach (var (item, name, directory) in ReadTree(source))
            {
                var target = Path.Combine(temp, name.Replace('/', Path.DirectorySeparatorChar));
                if (directory) Directory.CreateDirectory(target);
                else
                {
                    await using var output = CreateFile(target);
                    remaining -= await CopyFileAsync(item, output, remaining, token);
                }
            }
        });
    }

    internal static Task CompressAsync(string source, string destination, CancellationToken token)
    {
        if (destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Place the ZIP outside the source directory.");
        return PublishFileAsync(destination, async temp =>
        {
            await using var output = CreateFile(temp);
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                var isDirectory = IsDirectory(source);
                var name = Path.GetFileName(source);
                RequireSegment(name);
                var items = isDirectory ? ReadTree(source) : new[] { (source, name, false) };
                long remaining = FileOperationLimits.TreeBytes;
                foreach (var (item, entryName, directory) in items)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(directory ? entryName + "/" : entryName, CompressionLevel.Fastest);
                    if (directory) continue;
                    await using var entryStream = entry.Open();
                    remaining -= await CopyFileAsync(item, entryStream, remaining, token);
                }
            }
            if (output.Length > FileOperationLimits.ArchiveBytes) throw new InvalidDataException("ZIP exceeds its limit.");
        });
    }

    internal static async Task ExtractAsync(string source, string destination, CancellationToken token)
    {
        if (IsDirectory(source)) throw new InvalidDataException("Expected a ZIP file.");
        await using var input = File.OpenRead(source);
        if (input.Length > FileOperationLimits.ArchiveBytes) throw new InvalidDataException("ZIP exceeds its limit.");
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Too many ZIP entries.");

        await PublishDirectoryAsync(destination, async temp =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remaining = FileOperationLimits.TreeBytes;
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                var directory = entry.FullName.EndsWith('/');
                var name = directory ? entry.FullName[..^1] : entry.FullName;
                var parts = name.Split('/');
                var unixType = (entry.ExternalAttributes >> 16) & 0xf000;
                if (parts.Length > MaxDepth || name.Length > 512 || !seen.Add(name) ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000)) ||
                    entry.Length > remaining || (directory && entry.Length != 0))
                    throw new InvalidDataException("Unsafe or oversized ZIP entry.");
                foreach (var part in parts) RequireSegment(part);
                var target = parts.Aggregate(temp, Path.Combine);
                if (directory) Directory.CreateDirectory(target);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await using var output = CreateFile(target);
                    await using var entryStream = entry.Open();
                    var bytes = await CopyBoundedAsync(entryStream, output, remaining, token);
                    if (bytes != entry.Length) throw new InvalidDataException("ZIP entry length differs.");
                    remaining -= bytes;
                }
            }
        });
    }

    internal static Task UploadAsync(string destination, byte[] content, CancellationToken token) =>
        PublishFileAsync(destination, async temp =>
        {
            await using var output = CreateFile(temp);
            await output.WriteAsync(content, token);
        });

    // Streams a staged upload to disk without holding it in memory. The destination is checked before the
    // transfer starts, so a name clash never costs a 1 GiB download; the final move still refuses to overwrite.
    internal static async Task UploadStreamAsync(string destination, ManagedFileAction.StagedUpload staged, CancellationToken token)
    {
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Target exists.");
        await PublishFileAsync(destination, async temp =>
        {
            await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var input = await staged.OpenAsync(token);
            await VerifiedStreamCopy.CopyAsync(input, output, staged.SizeBytes, staged.Sha256, token);
            await output.FlushAsync(token);
        });
    }

    private static IEnumerable<(string Item, string Name, bool Directory)> ReadTree(string root)
    {
        var count = 0;
        return Traverse(root, "", 0);

        IEnumerable<(string, string, bool)> Traverse(string current, string prefix, int depth)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(current))
            {
                if (++count > MaxEntries || depth >= MaxDepth) throw new InvalidDataException("Directory tree exceeds its limit.");
                var part = Path.GetFileName(item);
                RequireSegment(part);
                var name = prefix + part;
                if (name.Length > 512) throw new InvalidDataException("File path exceeds its limit.");
                var directory = IsDirectory(item);
                yield return (item, name, directory);
                if (directory)
                    foreach (var child in Traverse(item, name + "/", depth + 1)) yield return child;
            }
        }
    }

    private static bool IsDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        return (attributes & FileAttributes.Directory) != 0;
    }

    private static void RequireSegment(string name)
    {
        if (!FileOperationLimits.IsSafeSegment(name)) throw new InvalidDataException("Invalid filename in archive or directory tree.");
    }

    private static async Task<long> CopyFileAsync(string path, Stream output, long remaining, CancellationToken token)
    {
        if (IsDirectory(path)) throw new InvalidDataException("Expected a file.");
        await using var input = File.OpenRead(path);
        if (input.Length > remaining) throw new InvalidDataException("File size exceeds its limit.");
        return await CopyBoundedAsync(input, output, remaining, token);
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, long remaining, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, token);
            if (read == 0) return total;
            total += read;
            if (total > remaining) throw new InvalidDataException("File size exceeds its limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    private static FileStream CreateFile(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

    private static string StagePath(string destination)
    {
        var parent = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Destination requires a parent.");
        if (!IsDirectory(parent)) throw new DirectoryNotFoundException();
        return Path.Combine(parent, ".esc-fm-" + Guid.NewGuid().ToString("N") + ".tmp");
    }

    private static async Task PublishFileAsync(string destination, Func<string, Task> populate)
    {
        var temp = StagePath(destination);
        try
        {
            await populate(temp);
            File.Move(temp, destination, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task PublishDirectoryAsync(string destination, Func<string, Task> populate)
    {
        var temp = StagePath(destination);
        Directory.CreateDirectory(temp);
        try
        {
            await populate(temp);
            Directory.Move(temp, destination);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
    }
}
