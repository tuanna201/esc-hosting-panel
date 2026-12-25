namespace Esc.Panel.Core;

/// <summary>One line of the purge report an Agent returns for a single resource.</summary>
public sealed record PurgeItemReport(string Kind, string Id, string Outcome, string? Code = null)
{
    public const string Deleted = "deleted";
    public const string Absent = "absent";
    public const string Skipped = "skipped";
    public const string Refused = "refused";
    public const string Failed = "failed";
    /// <summary>Resource is gone (now or already): the panel may mark its own record as deleted.</summary>
    public bool IsGone => Outcome is Deleted or Absent;
}

/// <summary>Exact names/paths the purge is allowed to touch. Pure functions, no I/O.</summary>
public static class SubscriptionPurgeNames
{
    public static string SiteFolder(Guid siteId) => siteId == Guid.Empty ? throw new ArgumentException("Site ID required.") : "ESC_" + siteId.ToString("N");
    public static string DatabaseName(Guid databaseId) => databaseId == Guid.Empty ? throw new ArgumentException("Database ID required.") : "escd_" + databaseId.ToString("N");
    public static string DatabaseLogin(Guid databaseId) => databaseId == Guid.Empty ? throw new ArgumentException("Database ID required.") : "escu_" + databaseId.ToString("N");

    public static bool IsSiteFolder(string? name) =>
        name is { Length: 36 } && name.StartsWith("ESC_", StringComparison.Ordinal) && name.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;

    public static bool IsTransferLogin(string? value) =>
        value is { Length: >= 3 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The recorded database/login must be exactly the managed names derived from the database ID.</summary>
    public static bool DatabaseNamesMatch(Guid databaseId, string? database, string? login) =>
        databaseId != Guid.Empty && string.Equals(database, DatabaseName(databaseId), StringComparison.Ordinal) && string.Equals(login, DatabaseLogin(databaseId), StringComparison.Ordinal);

    /// <summary>
    /// Parent folder that holds a site folder for a storage layout, computed without touching the disk.
    /// Layout 1: the private root itself. Layout 2: root/subscriptions/{subscriptionId:N}/sites.
    /// </summary>
    public static string SiteParent(string privateRoot, Guid? subscriptionId, int storageLayoutVersion)
    {
        if (string.IsNullOrWhiteSpace(privateRoot) || !Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        var root = Path.GetFullPath(privateRoot);
        if (storageLayoutVersion == 1) return root;
        if (storageLayoutVersion != 2 || subscriptionId is null || subscriptionId == Guid.Empty) throw new InvalidOperationException("Invalid managed storage layout.");
        return Path.Combine(root, "subscriptions", subscriptionId.Value.ToString("N"), "sites");
    }
}

/// <summary>Raised when a purge request is refused before or while deleting. The code is safe to show to an operator.</summary>
public sealed class PurgeRefusedException(string code) : InvalidOperationException("Purge refused: " + code)
{
    public string Code { get; } = code;
}

public sealed record SiteTreeDeletion(string Outcome, int FilesDeleted, int DirectoriesDeleted);

/// <summary>
/// Deletes exactly one managed site folder. It never follows links: any symlink, junction or other reparse point on the
/// way down to the folder, or inside it, makes the whole deletion refuse (nothing is deleted when it is found in the
/// pre-scan). Deletion is bottom-up, non-recursive per directory, and re-checks every entry just before deleting it.
/// </summary>
public static class SafeSiteTreeDeleter
{
    public static SiteTreeDeletion Delete(string privateRoot, string siteParent, string siteFolderName, Action? pace = null)
    {
        if (!SubscriptionPurgeNames.IsSiteFolder(siteFolderName)) throw new PurgeRefusedException("bad_site_folder");
        if (string.IsNullOrWhiteSpace(privateRoot) || !Path.IsPathFullyQualified(privateRoot) || string.IsNullOrWhiteSpace(siteParent) || !Path.IsPathFullyQualified(siteParent))
            throw new PurgeRefusedException("path_not_absolute");
        var root = TrimSeparator(Path.GetFullPath(privateRoot));
        var parent = TrimSeparator(Path.GetFullPath(siteParent));
        if (Path.GetPathRoot(root) is { } driveRoot && string.Equals(TrimSeparator(driveRoot), root, StringComparison.OrdinalIgnoreCase))
            throw new PurgeRefusedException("root_is_volume_root");
        if (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) && !parent.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new PurgeRefusedException("parent_outside_root");
        var target = Path.GetFullPath(Path.Combine(parent, siteFolderName));
        if (!string.Equals(Path.GetDirectoryName(target), parent, StringComparison.OrdinalIgnoreCase) || !string.Equals(Path.GetFileName(target), siteFolderName, StringComparison.Ordinal))
            throw new PurgeRefusedException("target_not_direct_child");

        // Every directory from the root down to the target's parent must be a real directory, not a link.
        var chain = new DirectoryInfo(root);
        if (!chain.Exists) return new("absent", 0, 0);
        RequireNotLink(chain);
        foreach (var part in parent.Length > root.Length ? parent[(root.Length + 1)..].Split(Path.DirectorySeparatorChar) : [])
        {
            chain = new DirectoryInfo(Path.Combine(chain.FullName, part));
            if (!chain.Exists && chain.LinkTarget is null) return new("absent", 0, 0);
            RequireNotLink(chain);
        }

        var info = new DirectoryInfo(target);
        if (!info.Exists)
        {
            if (info.LinkTarget is not null) throw new PurgeRefusedException("reparse_point");
            if (File.Exists(target)) throw new PurgeRefusedException("target_is_file");
            return new("absent", 0, 0);
        }
        RequireNotLink(info);

        Scan(info);
        var files = 0;
        var dirs = 0;
        DeleteDirectory(info, ref files, ref dirs, pace);
        if (Directory.Exists(target) || File.Exists(target)) throw new PurgeRefusedException("not_removed");
        return new("deleted", files, dirs);
    }

    private static void Scan(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (IsLink(entry)) throw new PurgeRefusedException("reparse_point_inside");
            if (entry is DirectoryInfo child) Scan(child);
        }
    }

    private static void DeleteDirectory(DirectoryInfo directory, ref int files, ref int dirs, Action? pace)
    {
        directory.Refresh();
        RequireNotLink(directory);
        foreach (var entry in directory.EnumerateFileSystemInfos().ToArray())
        {
            entry.Refresh();
            if (IsLink(entry)) throw new PurgeRefusedException("reparse_point_inside");
            if (entry is DirectoryInfo child) DeleteDirectory(child, ref files, ref dirs, pace);
            else
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0) entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
                files++;
                if (files % 200 == 0) pace?.Invoke();
            }
        }
        directory.Delete(false);
        dirs++;
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null;
    private static void RequireNotLink(DirectoryInfo directory) { if (IsLink(directory)) throw new PurgeRefusedException("reparse_point"); }
    private static string TrimSeparator(string path) => path.Length > 3 ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : path;
}

/// <summary>Names of the siblings next to a site folder, used to prove a deletion did not touch anything else.</summary>
public static class SiblingGuard
{
    public static IReadOnlyList<string> Capture(string parent, params string[] ignore)
    {
        var directory = new DirectoryInfo(parent);
        if (!directory.Exists) return [];
        return directory.EnumerateFileSystemInfos().Select(x => x.Name).Where(n => !ignore.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    public static void RequireUnchanged(IReadOnlyList<string> before, string parent, params string[] ignore)
    {
        if (!before.SequenceEqual(Capture(parent, ignore), StringComparer.Ordinal)) throw new PurgeRefusedException("siblings_changed");
    }

    /// <summary>
    /// After the last site of a subscription is gone, removes the empty layout folders
    /// root/subscriptions/{id}/sites and root/subscriptions/{id}. Only empty folders, never recursive, never a link.
    /// </summary>
    public static int RemoveEmptySubscriptionFolders(string privateRoot, Guid subscriptionId)
    {
        var parent = SubscriptionPurgeNames.SiteParent(privateRoot, subscriptionId, 2);
        var removed = 0;
        var identities = new DirectoryInfo(Path.Combine(parent, ".esc-identities"));
        foreach (var directory in new[] { identities, new DirectoryInfo(parent), new DirectoryInfo(Path.GetDirectoryName(parent)!) })
        {
            if (!directory.Exists) { if (directory.LinkTarget is not null) break; continue; }
            if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0) break;
            if (directory.EnumerateFileSystemInfos().Any()) break;
            directory.Delete(false);
            removed++;
        }
        return removed;
    }
}
