using System.Runtime.InteropServices;
using Esc.Panel.Core;

namespace Esc.Panel.Agent;

internal sealed record ServiceControlResult(bool Success, string State, string? ErrorCode);

// Starts, stops or restarts one Windows service from the fixed ServerServiceCatalog allow-list.
// No command line, script or free-form service name is involved: names and actions are re-validated here.
internal static class WindowsServiceControl
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004, ServiceStart = 0x0010, ServiceStop = 0x0020;
    private const uint ControlStop = 1;
    private const int ErrorServiceAlreadyRunning = 1056, ErrorServiceNotActive = 1062;
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, uint argc, IntPtr argv);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    internal static bool Enabled =>
        Environment.GetEnvironmentVariable("ESC_AGENT_SERVICE_CONTROL") == "1" && AgentExecutionPolicy.Allows("ESC_AGENT_LAB_SERVICE_CONTROL");

    internal static async Task<ServiceControlResult> ExecuteAsync(string service, string action, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "unsupported", "not-windows");
        if (!ServerServiceCatalog.IsAllowedAction(service, action)) return new(false, "unknown", "action-not-allowed");
        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) return new(false, "unavailable", "scm-unavailable");
        try
        {
            var handle = OpenService(manager, service, ServiceQueryStatus | ServiceStart | ServiceStop);
            if (handle == IntPtr.Zero) return new(false, "unavailable", "service-unavailable");
            try
            {
                if (action is "stop" or "restart")
                {
                    if (!ControlService(handle, ControlStop, out _) && Marshal.GetLastWin32Error() != ErrorServiceNotActive) return new(false, State(handle), "stop-failed");
                    if (!await WaitAsync(handle, 1, token)) return new(false, State(handle), "stop-timeout");
                }
                if (action is "start" or "restart")
                {
                    if (!StartService(handle, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != ErrorServiceAlreadyRunning) return new(false, State(handle), "start-failed");
                    if (!await WaitAsync(handle, 4, token)) return new(false, State(handle), "start-timeout");
                }
                return new(true, State(handle), null);
            }
            finally { CloseServiceHandle(handle); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static string State(IntPtr handle) => QueryServiceStatus(handle, out var status) ? status.CurrentState switch
    {
        1 => "stopped", 2 => "startPending", 3 => "stopPending", 4 => "running", 5 => "continuePending", 6 => "pausePending", 7 => "paused", _ => "unknown"
    } : "unavailable";

    private static async Task<bool> WaitAsync(IntPtr handle, uint wanted, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (QueryServiceStatus(handle, out var status) && status.CurrentState == wanted) return true;
            await Task.Delay(500, token);
        }
        return false;
    }
}
