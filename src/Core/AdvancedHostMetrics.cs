using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace Esc.Panel.Core;

public sealed record ProcessSummary(int Pid, string Name, long WorkingSetBytes, double CpuSeconds);
public sealed record NetworkSummary(long ReceivedBytes, long SentBytes, int InterfaceCount)
{
    public double? ReceivedBytesPerSecond { get; init; }
    public double? SentBytesPerSecond { get; init; }
}

// Read-only Windows inventory. Never read command lines, owners, paths or environment.
public static class AdvancedHostMetrics
{
    public const int MaxProcesses = 40;
    public static IReadOnlyList<ProcessSummary>? CollectProcesses()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var results = new List<ProcessSummary>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        var name = process.ProcessName;
                        var row = new ProcessSummary(process.Id, name.Length <= 128 ? name : name[..128],
                            process.WorkingSet64, process.TotalProcessorTime.TotalSeconds);
                        if (ValidProcess(row)) results.Add(row);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
                }
            }
            return results.OrderByDescending(p => p.WorkingSetBytes).ThenBy(p => p.Pid).Take(MaxProcesses).ToArray();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }
    private sealed record NetworkSample(NetworkSummary Summary, Dictionary<string,(long Received,long Sent)> Counters, long Timestamp);
    public static double? CounterRate(long before,long after,double seconds) =>
        before >= 0 && after >= before && double.IsFinite(seconds) && seconds >= 0.1 && seconds <= 30
            ? (after-before)/seconds : null;
    public static async Task<NetworkSummary?> CollectNetworkAsync(CancellationToken token)
    {
        var first=ReadNetwork();
        if(first is null)return null;
        await Task.Delay(TimeSpan.FromSeconds(1),token);
        var second=ReadNetwork();
        if(second is null)return null;
        var elapsed=Stopwatch.GetElapsedTime(first.Timestamp,second.Timestamp).TotalSeconds;
        if(first.Counters.Count!=second.Counters.Count || second.Counters.Any(x=>!first.Counters.TryGetValue(x.Key,out var old)||x.Value.Received<old.Received||x.Value.Sent<old.Sent))
            return second.Summary;
        return second.Summary with {
            ReceivedBytesPerSecond=CounterRate(first.Summary.ReceivedBytes,second.Summary.ReceivedBytes,elapsed),
            SentBytesPerSecond=CounterRate(first.Summary.SentBytes,second.Summary.SentBytes,elapsed)
        };
    }
    private static NetworkSample? ReadNetwork()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            long received = 0, sent = 0;
            int count = 0;
            var counters=new Dictionary<string,(long Received,long Sent)>(StringComparer.Ordinal);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                if (stats.BytesReceived < 0 || stats.BytesSent < 0) return null;
                received = checked(received + stats.BytesReceived);
                sent = checked(sent + stats.BytesSent);
                if(!counters.TryAdd(nic.Id,(stats.BytesReceived,stats.BytesSent)))return null;
                count++;
            }
            return count == 0 ? null : new(new(received,sent,count),counters,Stopwatch.GetTimestamp());
        }
        catch (Exception ex) when (ex is NetworkInformationException or Win32Exception or InvalidOperationException or NotSupportedException or OverflowException) { return null; }
    }
    private static bool ValidProcess(ProcessSummary? p) => p is { Pid: >= 0, WorkingSetBytes: >= 0, Name.Length: > 0 and <= 128 }
        && !string.IsNullOrWhiteSpace(p.Name) && !p.Name.Any(char.IsControl) && double.IsFinite(p.CpuSeconds) && p.CpuSeconds >= 0;
    public static bool IsValid(AgentTelemetry telemetry) =>
        (telemetry.Processes is null || (telemetry.Processes.Count <= MaxProcesses
            && telemetry.Processes.All(ValidProcess)
            && telemetry.Processes.Select(p => p.Pid).Distinct().Count() == telemetry.Processes.Count))
        && (telemetry.Network is null || (telemetry.Network is { ReceivedBytes: >= 0, SentBytes: >= 0, InterfaceCount: > 0 and <= 4096 } n && ValidRate(n.ReceivedBytesPerSecond) && ValidRate(n.SentBytesPerSecond)));
    private static bool ValidRate(double? rate)=>rate is null || (double.IsFinite(rate.Value) && rate.Value>=0 && rate.Value<=long.MaxValue);
}
