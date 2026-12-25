using Esc.Panel.Core;

internal static class ServerServiceTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL server services " + name); }

    public static void Run()
    {
        // Only fixed names are known; anything else is rejected.
        Check(ServerServiceCatalog.Find("W3SVC") is not null, "W3SVC listed");
        Check(ServerServiceCatalog.Find("w3svc") is null, "case sensitive");
        Check(ServerServiceCatalog.Find("W3SVC; calc") is null && ServerServiceCatalog.Find("") is null && ServerServiceCatalog.Find(null) is null, "free-form names refused");
        // IIS can be started or restarted but never stopped from the panel (the panel itself runs behind IIS).
        Check(ServerServiceCatalog.IsAllowedAction("W3SVC", "restart") && ServerServiceCatalog.IsAllowedAction("W3SVC", "start"), "IIS start/restart");
        Check(!ServerServiceCatalog.IsAllowedAction("W3SVC", "stop"), "IIS stop refused");
        Check(ServerServiceCatalog.IsAllowedAction("FTPSVC", "stop"), "FTP stop");
        // Read-only services and the Agent itself are never controllable.
        foreach (var name in new[] { "WAS", "Schedule", "EventLog", "MariaDB", "MySQL", "MSSQLSERVER", "ESCPanelAgentProduction" })
            foreach (var action in ServerServiceCatalog.Actions)
                Check(!ServerServiceCatalog.IsAllowedAction(name, action), name + " read-only");
        Check(!ServerServiceCatalog.IsAllowedAction("FTPSVC", "delete") && !ServerServiceCatalog.IsAllowedAction("FTPSVC", null) && !ServerServiceCatalog.IsAllowedAction("Unknown", "start"), "unknown action or service");
        // Telemetry for tenants never carries the service catalog or uptime.
        var host = new HostSnapshot("m", DateTimeOffset.UtcNow, 1, null, []);
        var telemetry = new AgentTelemetry(host, [new ServiceSnapshot("W3SVC", "running"), new ServiceSnapshot("WAS", "running")]) { ServiceCatalog = [new ServiceSnapshot("FTPSVC", "stopped")], UptimeSeconds = 5 };
        Check(telemetry.ForTenant().ServiceCatalog is null && telemetry.ForTenant().UptimeSeconds is null, "tenant telemetry stripped");
        Check(telemetry.ForHistory().ServiceCatalog is null, "history stripped");
        Console.WriteLine("PASS server service allow-list and telemetry scoping");
    }
}
