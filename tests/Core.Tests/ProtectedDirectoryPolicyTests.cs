using Esc.Panel.Core;

internal static class ProtectedDirectoryPolicyTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL protected directories " + name); }

    public static void Run()
    {
        void Dir(string? input, string expected) { Check(ProtectedDirectoryPolicy.TryNormalizeDir(input, out var d) && d == expected, "dir " + input + " -> " + d); }
        Dir("private", "private"); Dir("/private/", "private"); Dir("members/area 51", "members/area 51"); Dir("a//b", "a/b");
        foreach (var bad in new[] { null, "", "  ", "/", ".", "..", "../x", "a/../b", "a\\b", "C:/x", "//srv/share", "con", "a/nul", "a/b:stream", ".well-known", ".well-known/acme-challenge", ".WELL-KNOWN/x",
                     "PRIVAT~1", "a/PRIVAT~1/b", ".hidden", "a/.hidden", "trail.", "x\0y", new string('a', 201), ".esc-x" })
            Check(!ProtectedDirectoryPolicy.TryNormalizeDir(bad, out _), "dir refused " + bad);

        foreach (var good in new[] { "bob", "a.b-c_d", "User01", "123", new string('a', 32) }) Check(ProtectedDirectoryPolicy.ValidLogin(good), "login " + good);
        foreach (var bad in new[] { null, "", "ab", "-abc", ".abc", "a:b", "a b", "a/b", "abc\n", "tên", new string('a', 33) }) Check(!ProtectedDirectoryPolicy.ValidLogin(bad), "login refused " + bad);

        Check(ProtectedDirectoryPolicy.ValidPassword("Abcdefghi1") && ProtectedDirectoryPolicy.ValidPassword("with space and :colon!") && ProtectedDirectoryPolicy.ValidPassword(new string('x', 128)), "password accepted");
        foreach (var bad in new[] { null, "", "short", "123456789", new string('x', 129), "tab\there1234", "tiếng việt 123456", "line\nbreak12345" }) Check(!ProtectedDirectoryPolicy.ValidPassword(bad), "password refused " + bad);

        Check(ProtectedDirectoryPolicy.ValidRealm("Members area") && ProtectedDirectoryPolicy.ValidRealm(ProtectedDirectoryPolicy.DefaultRealm), "realm accepted");
        foreach (var bad in new[] { null, "", "   ", "say \"hi\"", "back\\slash", "tiếng", new string('r', 65), "line\nbreak" }) Check(!ProtectedDirectoryPolicy.ValidRealm(bad), "realm refused " + bad);
        Check(ProtectedDirectoryPolicy.OperationKind.Length <= 16, "operation kind fits website_operations.operation_kind");

        // Hashes: salted, verifiable, never the password, tamper-resistant parsing.
        var stored = ProtectedDirectoryHash.Hash("Correct-Horse-1");
        Check(stored.StartsWith("pbkdf2-sha256$210000$", StringComparison.Ordinal) && !stored.Contains("Correct", StringComparison.Ordinal) && stored.Length < 200, "hash shape");
        Check(ProtectedDirectoryHash.Verify("Correct-Horse-1", stored) && !ProtectedDirectoryHash.Verify("correct-horse-1", stored) && !ProtectedDirectoryHash.Verify("", stored) && !ProtectedDirectoryHash.Verify(null, stored), "verify");
        Check(ProtectedDirectoryHash.Hash("Correct-Horse-1") != stored, "salt differs between hashes");
        Check(ProtectedDirectoryHash.IsWellFormed(stored), "well formed");
        foreach (var bad in new[] { null, "", "plain", "pbkdf2-sha256$1$AAAA$AAAA", "pbkdf2-sha256$999999999$AAAA$AAAA", "pbkdf2-sha256$210000$!!$!!", "pbkdf2-sha256$210000$" + Convert.ToBase64String(new byte[15]) + "$" + Convert.ToBase64String(new byte[32]),
                     "pbkdf2-sha256$210000$" + Convert.ToBase64String(new byte[16]) + "$" + Convert.ToBase64String(new byte[31]), "sha1$210000$a$b", new string('a', 300) })
        {
            Check(!ProtectedDirectoryHash.IsWellFormed(bad) && !ProtectedDirectoryHash.Verify("anything", bad), "malformed hash refused " + bad);
        }
        Check(ProtectedDirectoryHash.FixedEquals(new byte[] { 1, 2 }, new byte[] { 1, 2 }) && !ProtectedDirectoryHash.FixedEquals(new byte[] { 1, 2 }, new byte[] { 1, 3 }) && !ProtectedDirectoryHash.FixedEquals(new byte[] { 1 }, new byte[] { 1, 2 }), "fixed equals");
        Console.WriteLine("PASS protected directory paths, users, passwords and PBKDF2 hashes");
    }
}
