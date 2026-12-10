using System.IO.Compression;
using System.Security.Cryptography;

namespace Esc.Panel.Core;

public sealed record PleskSelectedArtifact(string Entry, string Sha256, long Bytes);
public sealed record PleskStagingResult(string ExportSha256, PleskSelectedArtifact WebsiteFiles,
    PleskSelectedArtifact SqlServerBackup, string OutputDirectory);

// An explicit, offline handoff. No Plesk metadata is interpreted and no host is modified.
public static class PleskStagingPlan
{
    public static PleskStagingResult Stage(string exportPath, string expectedExportSha256,
        string websiteZipEntry, string sqlBakEntry, string outputDirectory)
    {
        if (!ValidSha(expectedExportSha256) || websiteZipEntry == sqlBakEntry ||
            string.IsNullOrWhiteSpace(websiteZipEntry) || string.IsNullOrWhiteSpace(sqlBakEntry) ||
            !websiteZipEntry.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            !sqlBakEntry.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Explicit website ZIP and SQL Server BAK entries are required.");
        var inspection = PleskArchivePreflight.Inspect(exportPath);
        if (!string.Equals(inspection.Sha256, expectedExportSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Plesk export checksum changed.");
        if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
            throw new IOException("Staging destination must not exist.");
        using var source = ZipFile.OpenRead(exportPath);
        var files = source.Entries.SingleOrDefault(x => x.FullName == websiteZipEntry && !x.FullName.EndsWith('/'));
        var database = source.Entries.SingleOrDefault(x => x.FullName == sqlBakEntry && !x.FullName.EndsWith('/'));
        if (files is null || database is null || files.Length is < 1 or > 20L * 1024 * 1024 * 1024 ||
            database.Length is < 1 or > 20L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Selected entries missing or outside staging limits.");
        // Never follow a pre-existing junction/symlink in any staging parent.
        var destination = Path.GetFullPath(outputDirectory);
        for (var current = Path.GetDirectoryName(destination); current is not null; current = Path.GetDirectoryName(current))
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Staging parent is a reparse point.");
        Directory.CreateDirectory(destination);
        // Copy the archive to disk first: ZipArchive buffers a non-seekable ZIP entry
        // in memory, which is unsafe for large Plesk exports.
        var web = CopyAndHash(files, Path.Combine(destination, "website.zip"));
        // This does not validate Plesk's IIS layout or SQL Server backup contents.
        using (var nested = ZipFile.OpenRead(Path.Combine(destination, "website.zip")))
        {
            if (nested.Entries.Count is < 1 or > 100_000) throw new InvalidDataException("Invalid website archive.");
            long total = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in nested.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                var parts = name.TrimEnd('/').Split('/');
                var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if (name.Length is < 1 or > 2048 || name.StartsWith('/') || name.Contains(':') ||
                    parts.Any(p => p is "" or "." or "..") || !names.Add(name.TrimEnd('/')) ||
                    unixType is not (0 or 0x8000 or 0x4000))
                    throw new InvalidDataException("Unsafe website archive path.");
                total = checked(total + entry.Length);
                if (total > 100L * 1024 * 1024 * 1024) throw new InvalidDataException("Website archive exceeds staging limits.");
            }
        }
        var db = CopyAndHash(database, Path.Combine(destination, "database.bak"));
        return new(inspection.Sha256,new(websiteZipEntry,web,files.Length),
            new(sqlBakEntry,db,database.Length),destination);
    }

    private static string CopyAndHash(ZipArchiveEntry entry, string path)
    {
        using var input = entry.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024]; long size = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            size = checked(size + read);
            if (size > entry.Length) throw new InvalidDataException("Expanded entry exceeds declared size.");
            output.Write(buffer,0,read); hash.AppendData(buffer,0,read);
        }
        if (size != entry.Length) throw new InvalidDataException("Expanded entry size mismatch.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool ValidSha(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
