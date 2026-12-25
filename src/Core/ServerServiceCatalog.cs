namespace Esc.Panel.Core;

// Fixed allow-list of Windows services the panel may show and, for a small subset, control.
// There is no free-form service name or command anywhere: a name that is not listed here is rejected.
public sealed record ManagedServiceDefinition(string Name, string Display, bool AllowStart, bool AllowStop, bool AllowRestart)
{
    public bool Controllable => AllowStart || AllowStop || AllowRestart;
}

public static class ServerServiceCatalog
{
    public static readonly IReadOnlyList<string> Actions = ["start", "stop", "restart"];

    // W3SVC is never stopped from the panel: the panel is served through IIS, so a stop could not be undone from it.
    public static readonly IReadOnlyList<ManagedServiceDefinition> All =
    [
        new("W3SVC", "World Wide Web Publishing (IIS)", true, false, true),
        new("WAS", "Windows Process Activation", false, false, false),
        new("FTPSVC", "Microsoft FTP Service", true, true, true),
        new("Schedule", "Task Scheduler", false, false, false),
        new("EventLog", "Windows Event Log", false, false, false),
        new("W32Time", "Windows Time", false, false, false),
        new("MariaDB", "MariaDB", false, false, false),
        new("MySQL", "MySQL", false, false, false),
        new("MSSQLSERVER", "SQL Server", false, false, false),
        new("ESCPanelAgentProduction", "ESC Panel Agent", false, false, false)
    ];

    public static ManagedServiceDefinition? Find(string? name) =>
        name is null ? null : All.FirstOrDefault(service => string.Equals(service.Name, name, StringComparison.Ordinal));

    public static bool IsAllowedAction(string? service, string? action)
    {
        var definition = Find(service);
        return definition is not null && action switch
        {
            "start" => definition.AllowStart,
            "stop" => definition.AllowStop,
            "restart" => definition.AllowRestart,
            _ => false
        };
    }
}
