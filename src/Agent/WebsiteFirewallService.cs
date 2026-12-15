using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Esc.Panel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace Esc.Panel.Agent;

internal sealed class WebsiteFirewallService(ILogger<WebsiteFirewallService> logger) : BackgroundService
{
    internal const string ServiceName = "ESCPanelFirewallLab";

    internal static async Task<int> RunAsync()
    {
        if (!WindowsServiceHelpers.IsWindowsService() ||
            Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FIREWALL") != "DISPOSABLE_VM_ONLY")
            return 64;

        using var account = WindowsIdentity.GetCurrent();
        if (!account.IsSystem || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ESC_AGENT_CLIENT_CERT_SHA256")))
            return 64;

        var builder = Host.CreateApplicationBuilder([]);
        builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(60));
        builder.Services.AddHostedService<WebsiteFirewallService>();
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var address = WebsiteFirewallAddress.Local(Environment.GetEnvironmentVariable("ESC_AGENT_FIREWALL_SITE_IP"));
        var ca = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CA");
        if (ca is null || !Path.IsPathFullyQualified(ca))
            throw new InvalidOperationException("Firewall service requires a local QA CA file.");
        using var certificate = AgentCertificateSource.LoadClient();
        using var root = X509CertificateLoader.LoadCertificateFromFile(ca);
        using var client = new LocalLabAgentClient(certificate, root);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Finish an acknowledged operation during SCM shutdown to avoid an uncertain firewall state.
                if (await client.RunFirewallOnceAsync(address) == LabAgentResult.NeedsAttention)
                    logger.LogWarning("The website firewall operation requires review.");
            }
            catch (Exception)
            {
                logger.LogWarning("Could not complete polling the website firewall queue.");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
