using Esc.Panel.Core;

internal static class FtpAccountPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL ftp accounts " + name); }

    public static void Run()
    {
        foreach (var good in new[] { "abc", "web_01", "A-b_c9", "abcdefghijklmnopqrst" }) Check(FtpAccountPolicy.ValidLogin(good), "login " + good);
        foreach (var bad in new[] { null, "", "ab", "1abc", "_abc", "abcdefghijklmnopqrstu", "a b c", "a.b.c", "ab;c", "admin", "Administrator", "GUEST", "ftp" })
            Check(!FtpAccountPolicy.ValidLogin(bad), "login refused " + bad);
        Check(FtpAccountPolicy.ValidPermission("read") && FtpAccountPolicy.ValidPermission("readwrite") && !FtpAccountPolicy.ValidPermission("write") && !FtpAccountPolicy.ValidPermission(null), "permission");

        void Home(string? input, string expected) { Check(FtpAccountPolicy.TryNormalizeHome(input, out var h) && h == expected, "home " + input + " -> " + h); }
        Home(null, ""); Home("", ""); Home("/", ""); Home("  /  ", ""); Home("uploads", "uploads"); Home("/uploads/", "uploads"); Home("a//b", "a/b"); Home("My Files/2026", "My Files/2026");
        foreach (var bad in new[] { "..", "../x", "a/../b", "a/./b", "./a", "a\\b", "C:/x", "c:", "//server/share", "a/b:stream", "con", "a/NUL", "aux.txt", "a/.", "trail.", "a/ lead", ".esc-identities", "a/.esc-x", "x\0y", new string('a', 201), "a/b/c/d/e/f/g/h/i/j/k/l/m", "bad*name", "q?x", "<x>" })
            Check(!FtpAccountPolicy.TryNormalizeHome(bad, out _), "home refused " + bad);

        var root = Path.Combine(Path.GetTempPath(), "siteroot");
        Check(FtpAccountPolicy.ResolveUnder(root, "") == Path.GetFullPath(root), "resolve root");
        Check(FtpAccountPolicy.ResolveUnder(root, "a/b") == Path.GetFullPath(Path.Combine(root, "a", "b")), "resolve child");
        foreach (var bad in new[] { "../x", "a/../../x", "/abs", "a/", "A//b" })
        {
            var threw = false; try { FtpAccountPolicy.ResolveUnder(root, bad); } catch (ArgumentException) { threw = true; }
            Check(threw, "resolve refuses " + bad);
        }
        var seen = new HashSet<string>();
        for (var i = 0; i < 20000; i++)
        {
            var login = FtpAccountPolicy.DefaultLogin(Guid.NewGuid());
            Check(login.Length == 20 && FtpAccountPolicy.ValidLogin(login) && seen.Add(login), "default login length, validity or uniqueness");
        }
        Console.WriteLine("PASS FTP account names, permissions and home directory confinement");
    }
}
