using Esc.Panel.Core;

internal static class SubUserPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL sub-user-policy " + name); }
    public static void Run()
    {
        Check(!SubUserPolicy.Blocks(null, "DELETE", "/api/v1/tenants/a/websites/1"), "owners are never restricted here");
        Check(!SubUserPolicy.Blocks("readonly", "GET", "/api/v1/tenants/a/websites"), "readonly may read");
        Check(!SubUserPolicy.Blocks("readonly", "HEAD", "/api/v1/tenants/a/websites"), "readonly may HEAD");
        foreach (var m in new[] { "POST", "PUT", "DELETE", "PATCH" })
            Check(SubUserPolicy.Blocks("readonly", m, "/api/v1/tenants/a/websites/1/ssl"), "readonly blocked " + m);
        Check(SubUserPolicy.Blocks("readonly", "POST", "/api/v1/contact"), "readonly cannot post outside tenants either");
        Check(!SubUserPolicy.Blocks("readonly", "POST", "/api/v1/auth/session"), "readonly may still sign in/out");
        Check(!SubUserPolicy.Blocks("manager", "POST", "/api/v1/tenants/a/websites"), "manager may change sites");
        Check(SubUserPolicy.Blocks("manager", "GET", "/api/v1/tenants/a/sub-users") && SubUserPolicy.Blocks("manager", "POST", "/api/v1/tenants/a/sub-users"), "manager cannot touch sub-users");
        Check(SubUserPolicy.Blocks("readonly", "GET", "/API/V1/TENANTS/a/SUB-USERS/x"), "case-insensitive");
        Check(SubUserPolicy.Blocks("root", "GET", "/api/v1/tenants/a/websites"), "unknown level fails closed");
        Check(SubUserPolicy.ValidLevel("readonly") && SubUserPolicy.ValidLevel("manager") && !SubUserPolicy.ValidLevel("admin") && !SubUserPolicy.ValidLevel(null), "levels");
        Check(SubUserPolicy.ValidUsername("jane.doe-1") && !SubUserPolicy.ValidUsername("Ab") && !SubUserPolicy.ValidUsername("UPPER") && !SubUserPolicy.ValidUsername("a b c"), "usernames");
        Console.WriteLine("PASS sub-user access policy");
    }
}
