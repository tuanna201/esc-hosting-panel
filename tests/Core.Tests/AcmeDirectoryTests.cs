using Esc.Panel.Core;

internal static class AcmeDirectoryTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL acme-directory " + name); }
    public static void Run()
    {
        Check(AcmeDirectory.Parse(null) == "staging" && AcmeDirectory.Parse("  ") == "staging" && AcmeDirectory.Parse("STAGING") == "staging", "default staging");
        Check(AcmeDirectory.Parse("Production") == "production", "production");
        foreach (var bad in new[] { "prod", "live", "https://acme-v02.api.letsencrypt.org/directory", "staging;production" })
        { var rejected = false; try { AcmeDirectory.Parse(bad); } catch (ArgumentException) { rejected = true; } Check(rejected, "reject " + bad); }
        Check(AcmeDirectory.UriFor("staging").Host.Contains("staging") && !AcmeDirectory.UriFor("production").Host.Contains("staging"), "uris");
        Check(AcmeDirectory.AgentAllowsProduction("1") && !AcmeDirectory.AgentAllowsProduction(null) && !AcmeDirectory.AgentAllowsProduction("true"), "agent consent is exact");
        Check(AcmeDirectory.ProductionKeyFileName(@"C:\keys\acme.production.dpapi") && !AcmeDirectory.ProductionKeyFileName(@"C:\keys\acme-staging-account.dpapi"), "key file name");
        Check(AcmeDirectory.RateLimitReason("staging", 99, 99) is null, "no guard on staging");
        Check(AcmeDirectory.RateLimitReason("production", 4, 0) == "acme-rate-limit-guard-weekly", "weekly guard");
        Check(AcmeDirectory.RateLimitReason("production", 3, 4) == "acme-rate-limit-guard-hourly", "hourly guard");
        Check(AcmeDirectory.RateLimitReason("production", 3, 3) is null, "below guard");
        Check(AcmeDirectory.IssuanceEnabled("DISPOSABLE_VM_ONLY", false, null) && !AcmeDirectory.IssuanceEnabled(null, false, null), "lab gate");
        Check(AcmeDirectory.IssuanceEnabled(null, true, "1") && !AcmeDirectory.IssuanceEnabled(null, true, "true") && !AcmeDirectory.IssuanceEnabled(null, true, null), "production switch is exact");
        Check(!AcmeDirectory.IssuanceEnabled(null, false, "1"), "production switch ignored outside a production service");
        Console.WriteLine("PASS ACME directory switch");
    }
}
