namespace Esc.Panel.Agent;

// Production execution is deliberately a separate opt-in from the production
// service and mTLS transport.  It prevents an enrolled Agent from acting on
// hosting resources until the service configuration explicitly enables it.
internal static class AgentExecutionPolicy
{
    internal static bool ProductionEnabled =>
        Environment.GetEnvironmentVariable("ESC_AGENT_PRODUCTION_SERVICE") == "1" &&
        Environment.GetEnvironmentVariable("ESC_AGENT_PRODUCTION_EXECUTION") == "1";

    internal static bool Allows(string labGate) =>
        ProductionEnabled || Environment.GetEnvironmentVariable(labGate) == "DISPOSABLE_VM_ONLY";

    internal static void Require(string labGate, string operation)
    {
        if (!Allows(labGate))
            throw new InvalidOperationException(operation + " is not enabled.");
    }

    internal static string? Value(string productionVariable, string labVariable) =>
        Environment.GetEnvironmentVariable(ProductionEnabled ? productionVariable : labVariable);

    internal static string Variable(string productionVariable, string labVariable) =>
        ProductionEnabled ? productionVariable : labVariable;
}
