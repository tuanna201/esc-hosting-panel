using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Esc.Panel.Core;

namespace Esc.Panel.Agent;

internal static class WebsiteFirewallLab
{
    internal static async Task<int> RunOnceAsync()
    {
        if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FIREWALL") != "DISPOSABLE_VM_ONLY")
        {
            Console.Error.WriteLine("The firewall test requires an isolated VM.");
            return 64;
        }

        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Administrative QA console is required.");

            var localAddress = WebsiteFirewallAddress.Local(Environment.GetEnvironmentVariable("ESC_AGENT_FIREWALL_SITE_IP"));
            var caPath = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CA") ??
                throw new InvalidOperationException("Local Agent CA required.");
            using var certificate = AgentCertificateSource.LoadClient();
            using var root = X509CertificateLoader.LoadCertificateFromFile(caPath);
            using var client = new LocalLabAgentClient(certificate, root);
            var result = await client.RunFirewallOnceAsync(localAddress);
            Console.WriteLine(result);
            return result == LabAgentResult.NeedsAttention ? 2 : 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Firewall test could not complete. Inspect the local VM and the queue state.");
            return 2;
        }
    }
}

public sealed partial class LocalLabAgentClient
{
    private sealed record FirewallLease(Guid RuleId, Guid OperationId, Guid LeaseToken, string LocalAddress,
        string RemoteAddress, string Action);

    internal async Task<LabAgentResult> RunFirewallOnceAsync(string approvedAddress)
    {
        if (telemetryOnly || http.BaseAddress != new Uri("https://127.0.0.1:18576") ||
            Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FIREWALL") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Firewall execution requires a local disposable VM.");

        using var claim = await http.PostAsync("/agent/v1/website-firewall/claim", null);
        if (claim.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        claim.EnsureSuccessStatusCode();
        var lease = await claim.Content.ReadFromJsonAsync<FirewallLease>() ??
            throw new InvalidOperationException("Firewall lease missing.");
        var success = false;
        try
        {
            if (lease.RuleId != Guid.Empty && lease.LeaseToken != Guid.Empty && lease.OperationId != Guid.Empty &&
                lease.LocalAddress == approvedAddress && lease.Action is ("enable" or "disable" or "remove"))
            {
                var remote = WebsiteFirewallAddress.Remote(lease.RemoteAddress, approvedAddress);
                success = await ExecuteFirewallAsync(lease.RuleId, lease.Action, approvedAddress, remote);
            }
        }
        catch (Exception)
        {
            // The controller only receives a success flag. Native diagnostics may reference local configuration.
        }

        using var response = await http.PostAsJsonAsync($"/agent/v1/website-firewall/{lease.RuleId:D}/complete",
            new { lease.OperationId, lease.LeaseToken, Success = success });
        response.EnsureSuccessStatusCode();
        return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    private static async Task<bool> ExecuteFirewallAsync(Guid ruleId, string action, string local, string remote)
    {
        using var script = typeof(LocalLabAgentClient).Assembly.GetManifestResourceStream("Esc.Panel.Agent.WebsiteFirewall.ps1") ??
            throw new InvalidOperationException("Embedded firewall command missing.");
        using var reader = new StreamReader(script);
        var source = await reader.ReadToEndAsync();
        var command = """
            $ErrorActionPreference = 'Stop'
            & {
            """ + "\n" + source + "\n" + """
            } -RuleId $env:ESC_FIREWALL_RULE -Action $env:ESC_FIREWALL_ACTION -WebsiteLocalAddress $env:ESC_FIREWALL_LOCAL -RemoteAddress $env:ESC_FIREWALL_REMOTE
            """;

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var shell = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            start.ArgumentList.Add(argument);
        start.Environment["ESC_FIREWALL_RULE"] = ruleId.ToString("D");
        start.Environment["ESC_FIREWALL_ACTION"] = action;
        start.Environment["ESC_FIREWALL_LOCAL"] = local;
        start.Environment["ESC_FIREWALL_REMOTE"] = remote;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows PowerShell did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, errors);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            await ((Task)Task.WhenAll(output, errors)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return false;
        }
    }
}
