namespace Esc.Panel.Core;

public sealed record PlacementLimits(bool Maintenance, int MaxSites, ulong MinFreeDiskBytes, int MaxCpuPercent, int MaxMemoryPercent);
public sealed record ServerHealthResult(bool Eligible, IReadOnlyList<string> Reasons);

public static class ServerHealth
{
    // Use the control plane receipt time: agent clocks are not trusted for freshness.
    public static ServerHealthResult Evaluate(bool enabled, bool enrolled, DateTimeOffset? receivedUtc,
        AgentTelemetry? snapshot, PlacementLimits? limits, long reservedSites, DateTimeOffset now)
    {
        var reasons = new List<string>();
        if (!enabled) reasons.Add("disabled");
        if (!enrolled) reasons.Add("unenrolled");
        if (limits is null) reasons.Add("policy-missing");
        else
        {
            if (limits.Maintenance) reasons.Add("maintenance");
            if (reservedSites >= limits.MaxSites) reasons.Add("site-capacity");
        }
        if (receivedUtc is null || receivedUtc > now || now - receivedUtc > TimeSpan.FromSeconds(120)) reasons.Add("telemetry-stale");
        if (snapshot?.Host is not { } host || snapshot.Services is null)
            reasons.Add("telemetry-incomplete");
        else
        {
            if (host.CpuPercent is not double cpu || !double.IsFinite(cpu) || cpu < 0 || cpu > 100) reasons.Add("cpu-unknown");
            else if (limits is not null && cpu > limits.MaxCpuPercent) reasons.Add("cpu-high");
            if (host.Memory is not { TotalBytes: > 0 } ram || ram.AvailableBytes > ram.TotalBytes) reasons.Add("memory-unknown");
            else if (limits is not null && 100.0 * (ram.TotalBytes - ram.AvailableBytes) / ram.TotalBytes > limits.MaxMemoryPercent) reasons.Add("memory-high");
            if (host.Disks is not { Count: > 0 } disks || disks.Any(d => d is null || d.TotalBytes <= 0 || d.AvailableBytes < 0 || d.AvailableBytes > d.TotalBytes)) reasons.Add("disk-unknown");
            else if (limits is not null && disks.Any(d => (ulong)d.AvailableBytes < limits.MinFreeDiskBytes)) reasons.Add("disk-low");
            foreach (var service in new[] { "W3SVC", "WAS" })
                if (snapshot.Services.Count(s => s is not null && s.Name == service && s.State == "running") != 1) reasons.Add(service + "-unavailable");
        }
        return new(reasons.Count == 0, reasons);
    }
}
