using System.Runtime.InteropServices;
namespace Esc.Panel.Core;
public record ServiceSnapshot(string Name, string State);
public static class WindowsServiceStatus
{
    private static readonly string[] ServiceNames = ["W3SVC", "WAS"];
    private const uint ScManagerConnect = 0x0001, ServiceQueryStatus = 0x0004;
    private const int ErrorServiceDoesNotExist = 1060, ErrorAccessDenied = 5;
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
    public static IReadOnlyList<ServiceSnapshot> Collect() => Query(ServiceNames);
    // Read-only state of every service in the fixed allow-list (see ServerServiceCatalog).
    public static IReadOnlyList<ServiceSnapshot> CollectCatalog() => Query(ServerServiceCatalog.All.Select(service => service.Name).ToArray());
    private static IReadOnlyList<ServiceSnapshot> Query(IReadOnlyList<string> ServiceNames)
    {
        if (!OperatingSystem.IsWindows()) return ServiceNames.Select(name => new ServiceSnapshot(name, "unsupported")).ToArray();
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) return ServiceNames.Select(name => new ServiceSnapshot(name, "unavailable")).ToArray();
        try
        {
            var results = new List<ServiceSnapshot>();
            foreach (var name in ServiceNames)
            {
                var service = OpenService(manager, name, ServiceQueryStatus);
                if (service == IntPtr.Zero)
                {
                    var error = Marshal.GetLastWin32Error();
                    results.Add(new(name, error == ErrorServiceDoesNotExist ? "notInstalled" : error == ErrorAccessDenied ? "accessDenied" : "unavailable"));
                    continue;
                }
                try
                {
                    var state = QueryServiceStatus(service, out var status) ? status.CurrentState switch
                    {
                        1 => "stopped", 2 => "startPending", 3 => "stopPending", 4 => "running",
                        5 => "continuePending", 6 => "pausePending", 7 => "paused", _ => "unknown"
                    } : "unavailable";
                    results.Add(new(name, state));
                }
                finally { CloseServiceHandle(service); }
            }
            return results;
        }
        finally { CloseServiceHandle(manager); }
    }
}
