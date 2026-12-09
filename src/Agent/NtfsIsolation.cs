using System.Security.AccessControl;
using System.Security.Principal;
namespace Esc.Panel.Agent;
/// <summary>Low-level alpha helper, not connected to provisioning. Requires an administrator-controlled root that untrusted users cannot modify.</summary>
public static class NtfsIsolation
{
    public static string CreateDirectory(string privateRoot, string tenantDirectoryName, SecurityIdentifier applicationSid)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(applicationSid);
        var parts = applicationSid.Value.Split('-');
        if (parts.Length != 9 || parts[0] != "S" || parts[1] != "1" || parts[2] != "5" || parts[3] != "82" || parts.Skip(4).Any(part => !uint.TryParse(part, out _)))
            throw new ArgumentException("Application identity must be a Windows service SID.", nameof(applicationSid));
        if (string.IsNullOrEmpty(tenantDirectoryName) || tenantDirectoryName.Length > 63 || !tenantDirectoryName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) throw new ArgumentException("Invalid directory name.", nameof(tenantDirectoryName));
        var root = Path.GetFullPath(privateRoot);
        var info = new DirectoryInfo(root);
        if (!info.Exists) throw new DirectoryNotFoundException("Private root must already exist.");
        for (var part = info; part is not null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point in root path.");
        var agentSid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Agent identity is unavailable.");
        var trusted = new HashSet<string>(StringComparer.Ordinal) { agentSid.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value };
        if (trusted.Contains(applicationSid.Value)) throw new ArgumentException("Application identity must be distinct from trusted system identities.", nameof(applicationSid));
        var rootAcl = info.GetAccessControl();
        if (!rootAcl.AreAccessRulesProtected || !trusted.Contains(rootAcl.GetOwner(typeof(SecurityIdentifier))?.Value ?? "")) throw new InvalidOperationException("Root ACL or owner is not private.");
        var rootRules = rootAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        if (rootRules.Any(rule => rule.IsInherited || (rule.AccessControlType == AccessControlType.Allow && !trusted.Contains(rule.IdentityReference.Value)))) throw new InvalidOperationException("Root grants access to an untrusted identity.");
        var volume = Path.GetPathRoot(root) ?? throw new InvalidOperationException("Invalid root volume.");
        if (!string.Equals(new DriveInfo(volume).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("NTFS is required.");
        var path = Path.Combine(root, tenantDirectoryName);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Target already exists.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        AddRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
        AddRule(security, applicationSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
        // Only call with a private, pre-secured parent; path existence checks alone do not prevent races.
        new DirectoryInfo(path).Create(security);
        return path;
    }
    private static void AddRule(DirectorySecurity security, SecurityIdentifier sid, FileSystemRights rights) =>
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
}
