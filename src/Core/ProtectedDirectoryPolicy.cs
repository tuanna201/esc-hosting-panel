namespace Esc.Panel.Core;

/// <summary>
/// Rules for password-protected website directories (Plesk "Password-protected directories", panel-managed variant).
/// Shared by the API, the data layer and the Agent so every layer refuses the same paths, names and passwords.
/// Option B of docs/password-protected-directories.md: users and password hashes live in the panel database, no
/// Windows accounts are created and the customer's web.config is never edited.
/// </summary>
public static class ProtectedDirectoryPolicy
{
    public const string OperationKind = "syncDirAuth"; // website_operations.operation_kind is VARCHAR(16)
    public const int MaxDirsPerSite = 20;
    public const int MaxUsersPerDir = 50;
    public const int MinPasswordLength = 10;
    public const int MaxPasswordLength = 128;
    public const string DefaultRealm = "Restricted area";

    /// <summary>Relative, '/'-separated, never the document root itself and never the ACME challenge folder.</summary>
    public static bool TryNormalizeDir(string? input, out string dir)
    {
        dir = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (!FtpAccountPolicy.TryNormalizeHome(input, out var home) || home.Length == 0) return false;
        var first = home.Split('/')[0];
        if (first.Equals(".well-known", StringComparison.OrdinalIgnoreCase)) return false; // HTTP-01 certificate validation must stay public
        if (home.Split('/').Any(p => p.Contains("~", StringComparison.Ordinal) || p.StartsWith('.'))) return false; // 8.3 short names and hidden folders
        dir = home;
        return true;
    }

    /// <summary>3–32 characters, starts with a letter or digit, then letters, digits, '.', '_' or '-'. Never contains ':' (Basic authentication separator).</summary>
    public static bool ValidLogin(string? value) =>
        value is { Length: >= 3 and <= 32 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>Printable ASCII only: browsers encode Basic credentials in different character sets, so anything else could never match reliably.</summary>
    public static bool ValidPassword(string? value) =>
        value is { Length: >= MinPasswordLength and <= MaxPasswordLength } && value.All(c => c is >= ' ' and <= '~');

    /// <summary>The text of the browser's sign-in prompt: printable ASCII without quotes or backslashes, so it can sit in a header safely.</summary>
    public static bool ValidRealm(string? value) =>
        value is { Length: >= 1 and <= 64 } && value.All(c => c is >= ' ' and <= '~' && c is not '"' and not '\\') && value.Trim().Length > 0;

    /// <summary>Folder where the Agent keeps the per-site user file that the IIS module reads. Same convention in module and Agent.</summary>
    public static string StateFileName(string poolName) => poolName + ".json";
}
