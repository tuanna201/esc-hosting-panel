using System.Runtime.InteropServices;
namespace Esc.Panel.Core;
public record MemorySnapshot(ulong TotalBytes, ulong AvailableBytes);
public record DiskSnapshot(string Name, long TotalBytes, long AvailableBytes);
public record HostSnapshot(string MachineName, DateTimeOffset CollectedAtUtc, double? CpuPercent, MemorySnapshot? Memory, IReadOnlyList<DiskSnapshot> Disks);
public sealed record DatabaseEngineSnapshot(string Engine, string Version);
public sealed record AgentTelemetry(HostSnapshot Host, IReadOnlyList<ServiceSnapshot> Services)
{
    // Optional extension: older agents and stored snapshots remain valid.
    public IReadOnlyList<ProcessSummary>? Processes { get; init; }
    public NetworkSummary? Network { get; init; }
    public IReadOnlyList<DatabaseEngineSnapshot>? DatabaseEngines { get; init; }
    // Optional, admin-only: allow-listed service states and machine uptime for the server management pages.
    public IReadOnlyList<ServiceSnapshot>? ServiceCatalog { get; init; }
    public long? UptimeSeconds { get; init; }
    public AgentTelemetry ForTenant() => this with { Processes = null, Network = null, ServiceCatalog = null, UptimeSeconds = null };
    public AgentTelemetry ForHistory() => this with { Processes = null, ServiceCatalog = null };
}
public static class HostMetrics
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    public static double? CalculateCpuPercent(long idleBefore, long kernelBefore, long userBefore, long idleAfter, long kernelAfter, long userAfter)
    {
        if (idleBefore < 0 || kernelBefore < 0 || userBefore < 0 || idleAfter < idleBefore || kernelAfter < kernelBefore || userAfter < userBefore) return null;
        var idle = idleAfter - idleBefore;
        var total = (double)(kernelAfter - kernelBefore) + (userAfter - userBefore);
        if (total <= 0 || idle > total) return null;
        return Math.Round(100.0 * (total - idle) / total, 1);
    }
    public static async Task<HostSnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        MemorySnapshot? memory = null;
        double? cpu = null;
        if (OperatingSystem.IsWindows())
        {
            var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref state)) memory = new(state.TotalPhys, state.AvailPhys);
            if (GetSystemTimes(out var i1, out var k1, out var u1))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                if (GetSystemTimes(out var i2, out var k2, out var u2)) cpu = CalculateCpuPercent(i1, k1, u1, i2, k2, u2);
            }
        }
        var disks = new List<DiskSnapshot>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try { if (drive.DriveType == DriveType.Fixed && drive.IsReady) disks.Add(new(drive.Name, drive.TotalSize, drive.AvailableFreeSpace)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(Environment.MachineName, DateTimeOffset.UtcNow, cpu, memory, disks);
    }
}
