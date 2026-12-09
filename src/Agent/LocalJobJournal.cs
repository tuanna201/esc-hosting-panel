using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Esc.Panel.Core;
namespace Esc.Panel.Agent;

// A new file is required for every job. Existing files deliberately block automatic replay.
internal sealed class LocalJobJournal : IProvisioningJournal, IDisposable
{
    private readonly FileStream stream;
    private LocalJobJournal(FileStream stream) => this.stream = stream;

    internal static LocalJobJournal Create(string privateRoot, Guid jobId)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("Job ID required.", nameof(jobId));
        var root = new DirectoryInfo(Path.GetFullPath(privateRoot));
        if (!root.Exists) throw new DirectoryNotFoundException("Private journal root must exist.");
        for (var part = root; part is not null; part = part.Parent)
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point in journal path.");
        var identity = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Agent identity unavailable.");
        var trusted = new HashSet<string>(StringComparer.Ordinal) {
            identity.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value
        };
        var acl = root.GetAccessControl();
        if (!acl.AreAccessRulesProtected || !trusted.Contains(acl.GetOwner(typeof(SecurityIdentifier))?.Value ?? ""))
            throw new InvalidOperationException("Journal root is not private.");
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        if (rules.Any(rule => rule.IsInherited || (rule.AccessControlType == AccessControlType.Allow && !trusted.Contains(rule.IdentityReference.Value))))
            throw new InvalidOperationException("Journal root grants untrusted access.");
        var file = Path.Combine(root.FullName, "ESCJOB_" + jobId.ToString("N") + ".jsonl");
        return new LocalJobJournal(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough));
    }

    public Task RecordAsync(string step, string state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, step, state }) + "\n";
        var data = Encoding.UTF8.GetBytes(line);
        stream.Write(data);
        stream.Flush(flushToDisk: true);
        return Task.CompletedTask;
    }
    public void Dispose() => stream.Dispose();
}
