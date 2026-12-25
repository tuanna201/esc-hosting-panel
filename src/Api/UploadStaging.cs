using System.Security.Cryptography;
using Esc.Panel.Core;

namespace Esc.Panel.Api;

// Holds browser uploads on the panel host's disk until the Windows agent has pulled them.
// One sparse-capable file per upload; chunks are written at their own offset so they can arrive in any order.
internal sealed class UploadStaging
{
    private const long FreeSpaceReserveBytes = 2L * 1024 * 1024 * 1024;
    private readonly string root;

    private UploadStaging(string root, long maxStagedBytes) { this.root = root; MaxStagedBytes = maxStagedBytes; }

    public long MaxStagedBytes { get; }

    public static UploadStaging? TryCreate(string? configuredRoot, string? configuredMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot) || !Path.IsPathFullyQualified(configuredRoot)) return null;
        var full = Path.GetFullPath(configuredRoot);
        Directory.CreateDirectory(full);
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return null;
        var max = long.TryParse(configuredMaxBytes, out var parsed) && parsed >= FileOperationLimits.UploadBytes ? parsed : 20L * 1024 * 1024 * 1024;
        return new(full, max);
    }

    public string PathFor(Guid uploadId) => Path.Combine(root, uploadId.ToString("N") + ".upload");

    public bool HasRoomFor(long sizeBytes)
    {
        try { return new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace - sizeBytes >= FreeSpaceReserveBytes; }
        catch (ArgumentException) { return true; } // UNC or unusual root: the write itself will still fail safely
    }

    public void Allocate(Guid uploadId, long sizeBytes)
    {
        using var file = new FileStream(PathFor(uploadId), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.SetLength(sizeBytes);
    }

    // Writes one chunk at its offset. Returns the SHA-256 of what was received, or null when the body is not exactly expectedLength.
    public async Task<string?> WriteChunkAsync(Guid uploadId, int chunkIndex, int expectedLength, Stream body, CancellationToken token)
    {
        await using var file = new FileStream(PathFor(uploadId), FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.Asynchronous);
        file.Seek((long)chunkIndex * FileOperationLimits.UploadChunkBytes, SeekOrigin.Begin);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        var total = 0;
        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, expectedLength - total + 1)), token);
            if (read == 0) break;
            total += read;
            if (total > expectedLength) return null;
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return total == expectedLength ? Convert.ToHexString(hash.GetHashAndReset()) : null;
    }

    public async Task<string> HashAsync(Guid uploadId, long expectedLength, CancellationToken token)
    {
        await using var file = new FileStream(PathFor(uploadId), FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != expectedLength) throw new InvalidDataException("Staged upload has the wrong size.");
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
    }

    public FileStream OpenRead(Guid uploadId) =>
        new(PathFor(uploadId), FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Delete(Guid uploadId)
    {
        try { File.Delete(PathFor(uploadId)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
