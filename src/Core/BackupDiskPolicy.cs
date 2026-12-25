namespace Esc.Panel.Core;

// Free-space guard for the Windows Agent's backup root. A backup that would fill the volume is refused up front
// (reported as failed, nothing is written) instead of starving the websites that share the disk.
public static class BackupDiskPolicy
{
    public const ulong DefaultReserveMb = 5 * 1024;
    public const ulong MinimumReserveMb = 100;
    public const ulong MaximumReserveMb = 10_000_000;

    // ESC_AGENT_BACKUP_MIN_FREE_MB. Anything unset, non-numeric or out of range falls back to the default.
    public static ulong ReserveBytes(string? configuredMb)
    {
        var mb = ulong.TryParse(configuredMb, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed is >= MinimumReserveMb and <= MaximumReserveMb ? parsed : DefaultReserveMb;
        return mb * 1024UL * 1024UL;
    }

    // Enough when the volume keeps at least the reserve free after the estimated size is written.
    public static bool HasEnough(ulong availableBytes, ulong reserveBytes, ulong estimatedBytes = 0)
        => availableBytes >= reserveBytes && availableBytes - reserveBytes >= estimatedBytes;
}
