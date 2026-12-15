using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Esc.Panel.Agent;
using Esc.Panel.Data;

internal static class WebsiteFirewallVmSmoke
{
    internal static async Task RunAsync(HttpClient api, LocalLabAgentClient agent, string adminToken, string localAddress, bool useService = false)
    {
        var id = Guid.NewGuid();
        var listUrl = "http://127.0.0.1:18575/api/v1/admin/servers/server-a/website-firewall";
        var url = $"{listUrl}/{id:D}";
        const string remoteAddress = "192.0.2.48/28";

        async Task<WebsiteFirewallRule?> ReadAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, listUrl);
            request.Headers.Authorization = new("Bearer", adminToken);
            using var response = await api.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var rules = await response.Content.ReadFromJsonAsync<WebsiteFirewallRule[]>();
            return rules?.SingleOrDefault(x => x.RuleId == id);
        }

        async Task ApplyAsync(string action)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = JsonContent.Create(new { localAddress, remoteAddress, action })
            };
            request.Headers.Authorization = new("Bearer", adminToken);
            using var response = await api.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Accepted)
                throw new Exception($"Windows firewall request failed for {action}: {response.StatusCode}.");
            if (!useService)
            {
                if (await agent.RunFirewallOnceAsync(localAddress) != LabAgentResult.Succeeded)
                    throw new Exception($"Windows firewall Agent failed for {action}.");
                return;
            }

            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(55))
            {
                var rule = await ReadAsync();
                if ((action == "remove" && rule is null) || rule?.AppliedAction == action) return;
                if (rule?.State == "failed") break;
                await Task.Delay(500);
            }
            throw new Exception($"Windows firewall service failed to acknowledge {action}.");
        }

        try
        {
            await ApplyAsync("enable");
            if (await RuleStateAsync(id) != "True")
                throw new Exception("The firewall rule is not enabled in the active policy.");
            using var request = new HttpRequestMessage(HttpMethod.Get, listUrl);
            request.Headers.Authorization = new("Bearer", adminToken);
            using var response = await api.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var rules = await response.Content.ReadFromJsonAsync<WebsiteFirewallRule[]>();
            if (rules?.SingleOrDefault(x => x.RuleId == id)?.AppliedAction != "enable")
                throw new Exception("API did not record the verified Agent result.");
            await ApplyAsync("disable");
            if (await RuleStateAsync(id) != "False")
                throw new Exception("The firewall rule did not become disabled.");
            await ApplyAsync("remove");
            if (await RuleStateAsync(id) != "")
                throw new Exception("The firewall rule remains after removal.");
        }
        finally
        {
            await RuleStateAsync(id, cleanup: true);
        }

        Console.WriteLine(useService
            ? "PASS Windows Server 2016 dedicated firewall service, mTLS, active policy and cleanup"
            : "PASS Windows Server 2016 firewall API, mTLS Agent, active policy and removal");
    }

    private static async Task<string> RuleStateAsync(Guid id, bool cleanup = false)
    {
        var store = cleanup ? "PersistentStore" : "ActiveStore";
        var action = cleanup ? "$rule | Remove-NetFirewallRule" : "$rule.Enabled";
        var command = "$ErrorActionPreference='Stop'; " +
            $"$rule=Get-NetFirewallRule -PolicyStore {store} | Where-Object {{ $_.Name -ceq 'ESC.WebsiteIpBlock.{id:N}' -and " +
            "$_.Group -ceq 'ESC Hosting Panel - Website IP Blocks' }; " +
            $"if ($rule) {{ {action} }}";
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new Exception("Firewall verification could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stderr;
        if (process.ExitCode != 0) throw new Exception("Firewall verification or cleanup failed.");
        return (await stdout).Trim();
    }
}
