using Esc.Panel.Core;

internal static class DatabaseUserPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL database user policy " + name); }

    public static void Run()
    {
        foreach (var good in new[] { "abc", "app_web", "A-b_c9", new string('a', 32) }) Check(DatabaseUserPolicy.ValidLabel(good), "label " + good);
        foreach (var bad in new[] { null, "", "ab", "1abc", "_abc", new string('a', 33), "a b c", "a.b", "ab;c", "a'b", "root", "ADMIN", "sa", "dbo", "mysql" })
            Check(!DatabaseUserPolicy.ValidLabel(bad), "label refused " + bad);
        Check(DatabaseUserPolicy.ValidAccess("full") && DatabaseUserPolicy.ValidAccess("read") && !DatabaseUserPolicy.ValidAccess("owner") && !DatabaseUserPolicy.ValidAccess(null) && !DatabaseUserPolicy.ValidAccess("FULL"), "access");
        Check(DatabaseUserPolicy.ValidEngine("mariadb") && DatabaseUserPolicy.ValidEngine("mysql") && DatabaseUserPolicy.ValidEngine("sqlserver") && !DatabaseUserPolicy.ValidEngine("postgresql") && !DatabaseUserPolicy.ValidEngine(null), "engine");
        foreach (var kind in new[] { "create", "sync", "password", "drop" }) Check(DatabaseUserPolicy.ValidOperationKind(kind), "kind " + kind);
        Check(!DatabaseUserPolicy.ValidOperationKind("grant") && !DatabaseUserPolicy.ValidOperationKind(null), "kind refused");

        var id = Guid.NewGuid();
        var login = DatabaseUserPolicy.LoginFor(id);
        Check(login.Length == 37 && DatabaseUserPolicy.IsManagedLogin(login) && DatabaseUserPolicy.LoginMatches(id, login), "login derived from the id");
        Check(!DatabaseUserPolicy.LoginMatches(Guid.NewGuid(), login) && !DatabaseUserPolicy.LoginMatches(id, null) && !DatabaseUserPolicy.LoginMatches(id, login.ToUpperInvariant()), "login of another user refused");
        var db = DatabaseUserPolicy.DatabaseNameFor(id);
        Check(DatabaseUserPolicy.IsManagedDatabase(db) && !DatabaseUserPolicy.IsManagedLogin(db) && !DatabaseUserPolicy.IsManagedDatabase(login), "database and login names are not interchangeable");
        // Only names this panel derives may ever reach a DROP or GRANT statement.
        foreach (var bad in new[] { null, "", "root", "escx_", "escx_" + new string('g', 32), "escx_" + new string('a', 31), "escx_" + new string('a', 33), "escx_" + new string('a', 31) + "`", "escx_" + new string('A', 32), "escu_" + new string('a', 32) })
            Check(!DatabaseUserPolicy.IsManagedLogin(bad), "unmanaged login refused " + bad);
        foreach (var bad in new[] { "mysql", "information_schema", "escd_" + new string('a', 31) + "'", "escd_" + new string('a', 31) + "]" })
            Check(!DatabaseUserPolicy.IsManagedDatabase(bad), "unmanaged database refused " + bad);
        var seen = new HashSet<string>();
        for (var i = 0; i < 20000; i++) Check(seen.Add(DatabaseUserPolicy.LoginFor(Guid.NewGuid())), "logins are unique");
        Console.WriteLine("PASS database user labels, access levels and derived engine names");
    }
}
