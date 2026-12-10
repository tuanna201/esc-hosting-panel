using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;

namespace Esc.Panel.Core;

public sealed record PleskArchiveInspection(string Sha256, int Entries, int MetadataFiles,
    long DeclaredUncompressedBytes, IReadOnlyList<string> MetadataPaths);

// Inspection only. Plesk exports are not ESC restore artifacts.
public static class PleskArchivePreflight
{
    public static PleskArchiveInspection Inspect(string path)
    {
        const long maxArchive = 20L * 1024 * 1024 * 1024;
        const long maxExpanded = 100L * 1024 * 1024 * 1024;
        if (!File.Exists(path)) throw new FileNotFoundException("Plesk export missing.", path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > maxArchive) throw new InvalidDataException("Export size outside inspection limits.");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 1 or > 100_000) throw new InvalidDataException("Invalid export entry count.");
        long expanded = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metadata = new List<string>();
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var parts = name.TrimEnd('/').Split('/');
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (name.Length is < 1 or > 2048 || name.StartsWith('/') || name.Contains(':') ||
                parts.Any(part => part is "" or "." or "..") ||
                unixType is not (0 or 0x8000 or 0x4000) || !names.Add(name.TrimEnd('/')))
                throw new InvalidDataException("Unsafe or duplicate export path.");
            expanded = checked(expanded + entry.Length);
            if (expanded > maxExpanded) throw new InvalidDataException("Expanded export exceeds inspection limit.");
            if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && !name.EndsWith('/'))
            {
                if (entry.Length > 8 * 1024 * 1024 || metadata.Count >= 1000)
                    throw new InvalidDataException("Plesk metadata exceeds inspection limits.");
                using var content = entry.Open();
                using var reader = XmlReader.Create(content, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 8 * 1024 * 1024, CloseInput = false });
                while (reader.Read()) { }
                metadata.Add(name);
            }
        }
        if (metadata.Count == 0) throw new InvalidDataException("No Plesk XML metadata found; export cannot be identified.");
        stream.Position = 0;
        var sha = Convert.ToHexString(SHA256.HashData(stream));
        return new(sha, zip.Entries.Count, metadata.Count, expanded, metadata);
    }
}
