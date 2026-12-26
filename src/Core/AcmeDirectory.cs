namespace Esc.Panel.Core;

// Which Let's Encrypt environment the panel asks the Agent to use. Staging is the default and the only value that needs no
// extra consent. Production needs two independent opt-ins: the panel (ESC_PANEL_ACME_DIRECTORY=production) and the Agent
// (ESC_AGENT_ACME_PRODUCTION=1). The panel never contacts Let's Encrypt itself.
public static class AcmeDirectory
{
    public const string Staging = "staging", Production = "production";
    public static readonly Uri StagingUri = new("https://acme-staging-v02.api.letsencrypt.org/directory");
    public static readonly Uri ProductionUri = new("https://acme-v02.api.letsencrypt.org/directory");

    // Margins below the published Let's Encrypt limits (5 duplicate certificates per week, 5 failed validations per hour per hostname).
    public const int DuplicateWeeklyGuard = 4, FailedHourlyGuard = 4;

    public static string Parse(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v switch { "" or Staging => Staging, Production => Production, _ => throw new ArgumentException("ACME directory must be 'staging' or 'production'.") };
    }

    public static Uri UriFor(string name) => Parse(name) == Production ? ProductionUri : StagingUri;

    public static bool AgentAllowsProduction(string? agentFlag) => agentFlag == "1";

    // The ACME issuance code path is gated. Labs use the DISPOSABLE_VM_ONLY acknowledgement. A production service refuses every
    // *_LAB_* variable at startup, so it has its own explicit switch (ESC_AGENT_ACME_ISSUANCE=1 on the Agent, ESC_PANEL_ACME_ISSUANCE=1
    // on the panel) that only counts on a production service.
    public static bool IssuanceEnabled(string? labValue, bool productionService, string? productionSwitch) =>
        labValue == "DISPOSABLE_VM_ONLY" || (productionService && productionSwitch == "1");

    // Production account keys are separate from staging ones; a distinct file name makes an accidental reuse of the staging key fail early.
    public static bool ProductionKeyFileName(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".production.dpapi", StringComparison.OrdinalIgnoreCase);

    public static string? RateLimitReason(string directory, int issuedLastWeek, int failedLastHour) =>
        Parse(directory) != Production ? null :
        issuedLastWeek >= DuplicateWeeklyGuard ? "acme-rate-limit-guard-weekly" :
        failedLastHour >= FailedHourlyGuard ? "acme-rate-limit-guard-hourly" : null;
}
