using Esc.Panel.Core;

internal static class BackupDiskPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL backup disk policy " + name); }

    public static void Run()
    {
        const ulong Mb = 1024UL * 1024UL;
        Check(BackupDiskPolicy.ReserveBytes(null) == 5 * 1024 * Mb && BackupDiskPolicy.ReserveBytes("") == 5 * 1024 * Mb, "default reserve");
        Check(BackupDiskPolicy.ReserveBytes("2048") == 2048 * Mb, "configured reserve");
        foreach (var bad in new[] { "abc", "-5", "99", "10000001", "1e3", " 2048", "2048 " , "0x10", "999999999999999999999999" })
            Check(BackupDiskPolicy.ReserveBytes(bad) == 5 * 1024 * Mb, "invalid value falls back: " + bad);
        Check(BackupDiskPolicy.HasEnough(10 * 1024 * Mb, 5 * 1024 * Mb), "plenty of space");
        Check(!BackupDiskPolicy.HasEnough(4 * 1024 * Mb, 5 * 1024 * Mb), "below reserve");
        Check(BackupDiskPolicy.HasEnough(5 * 1024 * Mb, 5 * 1024 * Mb), "exactly at reserve");
        Check(!BackupDiskPolicy.HasEnough(6 * 1024 * Mb, 5 * 1024 * Mb, 2 * 1024 * Mb), "estimate would eat the reserve");
        Check(BackupDiskPolicy.HasEnough(8 * 1024 * Mb, 5 * 1024 * Mb, 2 * 1024 * Mb), "estimate fits");
        Check(!BackupDiskPolicy.HasEnough(0, 0, 1), "empty volume");
        Console.WriteLine("PASS backup disk reserve policy");
    }
}
