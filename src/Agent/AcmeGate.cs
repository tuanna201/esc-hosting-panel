namespace Esc.Panel.Agent;

internal static class AcmeGate
{
    internal static bool Enabled => Esc.Panel.Core.AcmeDirectory.IssuanceEnabled(
        Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING"),
        Environment.GetEnvironmentVariable("ESC_AGENT_PRODUCTION_SERVICE") == "1",
        Environment.GetEnvironmentVariable("ESC_AGENT_ACME_ISSUANCE"));
}
