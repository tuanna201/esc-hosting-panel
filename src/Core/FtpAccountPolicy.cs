namespace Esc.Panel.Core;

/// <summary>
/// Rules for the additional FTPS accounts of one website (Plesk "FTP Access"). Shared by the API, the data layer and
/// the Agent so every layer refuses the same names, home directories and permissions.
/// </summary>
public static class FtpAccountPolicy
{
    public const int MaxLoginLength = 20; // Windows SAM account names are limited to 20 characters.
    public const int MaxHomeLength = 200;
    public const int MaxHomeDepth = 12;
    public const int MaxAccountsPerSite = 50;
    public const string Read = "read";
    public const string ReadWrite = "readwrite";

    private static readonly HashSet<string> ReservedLogins = new(StringComparer.OrdinalIgnoreCase)
    {
        "administrator","admin","guest","system","root","ftp","anonymous","defaultaccount","wdagutilityaccount","iusr","iis_iusrs","network","service","local","users"
    };
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con","prn","aux","nul","com1","com2","com3","com4","com5","com6","com7","com8","com9","lpt1","lpt2","lpt3","lpt4","lpt5","lpt6","lpt7","lpt8","lpt9"
    };

    /// <summary>3–20 characters, starts with a letter, then letters, digits, '-' or '_'; reserved names are refused.</summary>
    public static bool ValidLogin(string? value) =>
        value is { Length: >= 3 and <= MaxLoginLength } && char.IsAsciiLetter(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && !ReservedLogins.Contains(value);

    /// <summary>Default login reserved with a new website: "esc" + 17 hex characters of its id = 20 characters, the Windows limit.</summary>
    public static string DefaultLogin(Guid siteId) => "esc" + siteId.ToString("N")[..17];

    public static bool ValidPermission(string? value) => value is Read or ReadWrite;

    /// <summary>
    /// Turns a typed home directory into the canonical form stored and sent to the Agent: relative to the website
    /// document root, '/'-separated, no leading or trailing slash. The empty string is the document root itself.
    /// Returns false for anything that could leave the document root or hit special Windows names.
    /// </summary>
    public static bool TryNormalizeHome(string? input, out string home)
    {
        home = "";
        if (input is null) return true;
        var value = input.Trim();
        if (value.Length > MaxHomeLength) return false;
        if (value.Contains('\\') || value.Contains(':') || value.Any(char.IsControl)) return false;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (value.StartsWith("//", StringComparison.Ordinal) || parts.Length > MaxHomeDepth) return false;
        foreach (var part in parts)
        {
            if (part is "." or ".." || part.Length > 64) return false;
            if (part.EndsWith('.') || part.EndsWith(' ') || part.StartsWith(' ')) return false;
            if (!part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ')) return false;
            var stem = part.Contains('.') ? part[..part.IndexOf('.')] : part;
            if (ReservedNames.Contains(stem.TrimEnd())) return false;
            if (part.StartsWith(".esc-", StringComparison.OrdinalIgnoreCase)) return false;
        }
        home = string.Join('/', parts);
        return true;
    }

    /// <summary>Resolves a normalized home under the document root and refuses anything outside it.</summary>
    public static string ResolveUnder(string contentRoot, string normalizedHome)
    {
        var root = Path.GetFullPath(contentRoot);
        if (!TryNormalizeHome(normalizedHome, out var again) || again != normalizedHome) throw new ArgumentException("Invalid FTP home directory.");
        var target = normalizedHome.Length == 0 ? root : Path.GetFullPath(normalizedHome.Split('/').Aggregate(root, Path.Combine));
        if (!string.Equals(target, root, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("FTP home directory escapes the website.");
        return target;
    }
}
