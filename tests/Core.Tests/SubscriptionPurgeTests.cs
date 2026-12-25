using Esc.Panel.Core;

/// <summary>Subscription data deletion: path confinement, link refusal, name matching and idempotence (real files in a temp folder).</summary>
internal static class SubscriptionPurgeTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static string Refused(Action action)
    {
        try { action(); }
        catch (PurgeRefusedException refused) { return refused.Code; }
        throw new Exception("FAIL expected a refusal");
    }
    private static bool CanSymlink(string scratch)
    {
        try { Directory.CreateSymbolicLink(Path.Combine(scratch, "probe-link"), scratch); Directory.Delete(Path.Combine(scratch, "probe-link")); return true; }
        catch { return false; }
    }

    public static void Run()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "esc-purge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            Names();
            Delete(scratch);
            Confinement(scratch);
            Links(scratch);
            Siblings(scratch);
            Console.WriteLine("PASS subscription data deletion: confinement, links/junctions, siblings, names, idempotence");
        }
        finally { try { Directory.Delete(scratch, true); } catch { } }
    }

    private static void Names()
    {
        var site = Guid.NewGuid(); var db = Guid.NewGuid();
        Check(SubscriptionPurgeNames.SiteFolder(site) == "ESC_" + site.ToString("N") && SubscriptionPurgeNames.IsSiteFolder(SubscriptionPurgeNames.SiteFolder(site)), "site folder name");
        foreach (var bad in new[] { null, "", "ESC_", "ESC_" + site.ToString("N").ToUpperInvariant(), "esc_" + site.ToString("N"), "ESC_" + site.ToString("N") + "x", "..", "ESC_/../" + site.ToString("N")[..24], "ESC_" + site.ToString("D") })
            Check(!SubscriptionPurgeNames.IsSiteFolder(bad), "bad site folder accepted: " + bad);
        Check(SubscriptionPurgeNames.DatabaseNamesMatch(db, "escd_" + db.ToString("N"), "escu_" + db.ToString("N")), "db names match");
        Check(!SubscriptionPurgeNames.DatabaseNamesMatch(db, "escd_" + Guid.NewGuid().ToString("N"), "escu_" + db.ToString("N")), "other database name accepted");
        Check(!SubscriptionPurgeNames.DatabaseNamesMatch(db, "escd_" + db.ToString("N"), "root"), "foreign login accepted");
        Check(!SubscriptionPurgeNames.DatabaseNamesMatch(db, "mysql", "escu_" + db.ToString("N")), "system database accepted");
        Check(!SubscriptionPurgeNames.DatabaseNamesMatch(Guid.Empty, "escd_" + Guid.Empty.ToString("N"), "escu_" + Guid.Empty.ToString("N")), "empty id accepted");
        foreach (var bad in new[] { "", "ab", "a b", "a;b", "..\\x", "x/y", new string('a', 33) }) Check(!SubscriptionPurgeNames.IsTransferLogin(bad), "bad login accepted: " + bad);
        Check(SubscriptionPurgeNames.IsTransferLogin("shop_01-ftp"), "good login rejected");
        var root = Path.Combine(Path.GetTempPath(), "x-root");
        Check(SubscriptionPurgeNames.SiteParent(root, null, 1) == Path.GetFullPath(root), "layout 1 parent");
        var sub = Guid.NewGuid();
        Check(SubscriptionPurgeNames.SiteParent(root, sub, 2) == Path.Combine(Path.GetFullPath(root), "subscriptions", sub.ToString("N"), "sites"), "layout 2 parent");
        Refused2(() => SubscriptionPurgeNames.SiteParent(root, null, 2));
        Refused2(() => SubscriptionPurgeNames.SiteParent(root, sub, 3));
        Refused2(() => SubscriptionPurgeNames.SiteParent("relative/path", sub, 2));
    }
    private static void Refused2(Action action) { try { action(); } catch (InvalidOperationException) { return; } catch (ArgumentException) { return; } throw new Exception("FAIL expected rejection"); }

    private static string Layout(string scratch, out string root, out string parent, out string folder, out Guid subscription, out Guid site)
    {
        root = Path.Combine(scratch, "root-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        subscription = Guid.NewGuid(); site = Guid.NewGuid();
        parent = SubscriptionPurgeNames.SiteParent(root, subscription, 2);
        Directory.CreateDirectory(parent);
        folder = SubscriptionPurgeNames.SiteFolder(site);
        return Path.Combine(parent, folder);
    }

    private static void Fill(string target)
    {
        Directory.CreateDirectory(Path.Combine(target, "httpdocs", "wp-content", "uploads", "2026"));
        Directory.CreateDirectory(Path.Combine(target, "logs"));
        File.WriteAllText(Path.Combine(target, "httpdocs", "index.php"), "<?php echo 1;");
        File.WriteAllText(Path.Combine(target, "httpdocs", "wp-content", "uploads", "2026", "a.jpg"), "jpg");
        var readOnly = Path.Combine(target, "logs", "ro.log"); File.WriteAllText(readOnly, "x"); File.SetAttributes(readOnly, FileAttributes.ReadOnly);
    }

    private static void Delete(string scratch)
    {
        var target = Layout(scratch, out var root, out var parent, out var folder, out var subscription, out _);
        Fill(target);
        // A neighbouring site and the identities folder of the same subscription must survive untouched.
        var neighbour = Path.Combine(parent, SubscriptionPurgeNames.SiteFolder(Guid.NewGuid())); Directory.CreateDirectory(neighbour); File.WriteAllText(Path.Combine(neighbour, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(parent, ".esc-identities")); File.WriteAllText(Path.Combine(parent, ".esc-identities", "login.ftp"), "x");
        var before = SiblingGuard.Capture(parent, folder, ".esc-identities");
        var paced = 0;
        var result = SafeSiteTreeDeleter.Delete(root, parent, folder, () => paced++);
        Check(result.Outcome == "deleted" && result.FilesDeleted == 3 && result.DirectoriesDeleted == 6 && !Directory.Exists(target), "site tree deleted incl. read-only file");
        Check(File.ReadAllText(Path.Combine(neighbour, "keep.txt")) == "keep" && File.Exists(Path.Combine(parent, ".esc-identities", "login.ftp")), "neighbour or identities touched");
        SiblingGuard.RequireUnchanged(before, parent, folder, ".esc-identities");
        Check(SafeSiteTreeDeleter.Delete(root, parent, folder).Outcome == "absent", "second delete not idempotent");
        // Large tree is paced.
        var big = Path.Combine(parent, SubscriptionPurgeNames.SiteFolder(Guid.NewGuid())); Directory.CreateDirectory(big);
        for (var i = 0; i < 450; i++) File.WriteAllText(Path.Combine(big, i + ".txt"), "x");
        paced = 0; SafeSiteTreeDeleter.Delete(root, parent, Path.GetFileName(big), () => paced++);
        Check(paced == 2, "pacing callback count " + paced);
        // Last site gone: empty layout folders are removed but a non-empty identities folder keeps the chain.
        Directory.Delete(neighbour, true);
        Check(SiblingGuard.RemoveEmptySubscriptionFolders(root, subscription) == 0 && Directory.Exists(parent), "removed non-empty identities chain");
        File.Delete(Path.Combine(parent, ".esc-identities", "login.ftp"));
        Check(SiblingGuard.RemoveEmptySubscriptionFolders(root, subscription) == 3 && !Directory.Exists(Path.GetDirectoryName(parent)!) && Directory.Exists(Path.Combine(root, "subscriptions")) && Directory.Exists(root), "empty subscription folders not removed exactly");
        Check(SiblingGuard.RemoveEmptySubscriptionFolders(root, subscription) == 0, "empty folder removal not idempotent");
    }

    private static void Confinement(string scratch)
    {
        var target = Layout(scratch, out var root, out var parent, out var folder, out _, out _);
        Fill(target);
        var other = Path.Combine(scratch, "elsewhere"); Directory.CreateDirectory(other);
        var otherSite = Path.Combine(other, folder); Directory.CreateDirectory(otherSite); File.WriteAllText(Path.Combine(otherSite, "x"), "x");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, other, folder)) == "parent_outside_root", "parent outside root accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, Path.Combine(root, "..", "elsewhere"), folder)) == "parent_outside_root", "dotdot parent accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, "..")) == "bad_site_folder", "dotdot folder accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, "../" + folder)) == "bad_site_folder", "traversal folder accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, "subscriptions")) == "bad_site_folder", "non-site folder accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete("relative", parent, folder)) == "path_not_absolute", "relative root accepted");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(Path.GetPathRoot(root)!, Path.GetPathRoot(root)!, folder)) == "root_is_volume_root", "volume root accepted");
        Check(File.Exists(Path.Combine(otherSite, "x")) && File.Exists(Path.Combine(target, "httpdocs", "index.php")), "confinement refusal deleted something");
        // A plain file where the site folder should be.
        var fileSite = Path.Combine(parent, SubscriptionPurgeNames.SiteFolder(Guid.NewGuid())); File.WriteAllText(fileSite, "x");
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, Path.GetFileName(fileSite))) == "target_is_file" && File.Exists(fileSite), "file target not refused");
        // Missing parent chain is simply "absent".
        Check(SafeSiteTreeDeleter.Delete(root, Path.Combine(root, "subscriptions", "nope", "sites"), folder).Outcome == "absent", "missing parent not absent");
    }

    private static void Links(string scratch)
    {
        if (!CanSymlink(scratch)) { Console.WriteLine("SKIP link tests (symbolic links not available)"); return; }
        var victim = Path.Combine(scratch, "victim-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "precious.txt"), "precious");
        // 1. The site folder itself is a link to someone else's data.
        var target = Layout(scratch, out var root, out var parent, out var folder, out _, out _);
        Directory.CreateSymbolicLink(target, victim);
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, folder)) == "reparse_point" && File.Exists(Path.Combine(victim, "precious.txt")), "linked site folder deleted/followed");
        // 2. A link inside the tree: nothing at all is deleted (pre-scan), and the link target survives.
        Directory.Delete(target, false);
        Fill(target);
        Directory.CreateSymbolicLink(Path.Combine(target, "httpdocs", "evil"), victim);
        File.CreateSymbolicLink(Path.Combine(target, "logs", "evil.txt"), Path.Combine(victim, "precious.txt"));
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root, parent, folder)) == "reparse_point_inside", "inner link accepted");
        Check(File.Exists(Path.Combine(target, "httpdocs", "index.php")) && File.Exists(Path.Combine(victim, "precious.txt")), "refused deletion still deleted files");
        // 3. An ancestor (the sites folder) is a link: the same folder name in the link target must not be deleted.
        var t2 = Layout(scratch, out var root2, out var parent2, out var folder2, out _, out _);
        var real = Path.Combine(victim, "sites-real"); Directory.CreateDirectory(Path.Combine(real, folder2)); File.WriteAllText(Path.Combine(real, folder2, "mine.txt"), "mine");
        Directory.Delete(parent2); Directory.CreateSymbolicLink(parent2, real);
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root2, parent2, folder2)) == "reparse_point" && File.Exists(Path.Combine(real, folder2, "mine.txt")), "linked ancestor followed");
        // 4. Dangling link where the site folder should be.
        var t3 = Layout(scratch, out var root3, out var parent3, out var folder3, out _, out _);
        Directory.CreateSymbolicLink(t3, Path.Combine(scratch, "does-not-exist"));
        Check(Refused(() => SafeSiteTreeDeleter.Delete(root3, parent3, folder3)) == "reparse_point", "dangling link accepted");
        // 5. The private root itself is a link.
        var linkedRoot = Path.Combine(scratch, "linked-root-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateSymbolicLink(linkedRoot, victim);
        Directory.CreateDirectory(Path.Combine(victim, "sites-x"));
        Check(Refused(() => SafeSiteTreeDeleter.Delete(linkedRoot, linkedRoot, SubscriptionPurgeNames.SiteFolder(Guid.NewGuid()))) == "reparse_point", "linked root accepted");
        Check(File.ReadAllText(Path.Combine(victim, "precious.txt")) == "precious", "victim data changed");
    }

    private static void Siblings(string scratch)
    {
        var target = Layout(scratch, out _, out var parent, out var folder, out _, out _);
        Directory.CreateDirectory(target);
        var before = SiblingGuard.Capture(parent, folder);
        Check(before.Count == 0, "siblings not empty");
        Directory.CreateDirectory(Path.Combine(parent, "ESC_" + new string('a', 32)));
        Check(Refused(() => SiblingGuard.RequireUnchanged(before, parent, folder)) == "siblings_changed", "sibling change not detected");
        Check(SiblingGuard.Capture(Path.Combine(scratch, "no-such-dir")).Count == 0, "missing parent capture");
    }
}
