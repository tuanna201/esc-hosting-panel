using System.Text;

namespace Esc.Panel.Api;

// Secrets may be injected as configuration values for the existing local lab,
// or read from individual files in an externally ACL-protected directory.
// Never write secret values or paths into exception messages.
internal static class PanelSecretSource
{
    internal static string? Read(IConfiguration config, string name)
    {
        var inline = config[name];
        var path = config[name + "_FILE"];
        if (string.IsNullOrWhiteSpace(path)) return inline;
        if (!string.IsNullOrEmpty(inline)) throw new InvalidOperationException("Conflicting secret configuration for " + name + ".");
        try
        {
            if (!Path.IsPathFullyQualified(path)) throw new IOException();
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            for (var parent = file.Directory; parent is not null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 16384) throw new IOException();
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            var value = reader.ReadToEnd().TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(value) || value.Length > 16384 || value.Any(char.IsControl)) throw new IOException();
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("Cannot read protected secret " + name + ".");
        }
    }
}
