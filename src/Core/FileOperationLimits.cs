namespace Esc.Panel.Core;

public static class FileOperationLimits
{
    public const int TransferBytes = 1024 * 1024;
    public const int TreeBytes = 16 * TransferBytes;
    public const int ArchiveBytes = 17 * TransferBytes;

    public static bool IsExtended(string? kind) => kind is "upload" or "copy" or "compress" or "extract";

    public static bool IsSafeSegment(string name)
    {
        if (name.Length is < 1 or > 128 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
            return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
              "123456789¹²³".Contains(stem[3]));
    }
}
