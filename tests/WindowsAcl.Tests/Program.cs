using System.Security.AccessControl;
using System.Security.Principal;
using Esc.Panel.Agent;
if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("Windows required."); return 2; }
var workspace = Path.GetFullPath(Environment.CurrentDirectory);
var parent = Path.Combine(workspace, ".tools", "acl-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
var sid = WindowsIdentity.GetCurrent().User ?? throw new Exception("Missing current SID.");
var parentSecurity = new DirectorySecurity();
parentSecurity.SetAccessRuleProtection(true, false);
foreach (var id in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
 parentSecurity.AddAccessRule(new FileSystemAccessRule(id, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
new DirectoryInfo(parent).Create(parentSecurity);
var applicationSid = new SecurityIdentifier("S-1-5-82-111111-222222-333333-444444-555555");
var path = NtfsIsolation.CreateDirectory(parent, "test-site", applicationSid);
var security = new DirectoryInfo(path).GetAccessControl();
if (!security.AreAccessRulesProtected) throw new Exception("ACL inheritance remains enabled.");
var expected = new HashSet<string> { applicationSid.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value };
var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
if (rules.Length == 0 || rules.Any(rule => rule.IsInherited || rule.AccessControlType != AccessControlType.Allow || !expected.Contains(rule.IdentityReference.Value))) throw new Exception("Unexpected ACL entry.");
foreach (var id in expected) if (!rules.Any(rule => rule.IdentityReference.Value == id)) throw new Exception("Required principal missing from ACL.");
try { NtfsIsolation.CreateDirectory(parent, "test-site", applicationSid); throw new Exception("Existing directory was accepted."); } catch (IOException) { }
try { NtfsIsolation.CreateDirectory(parent, "../escape", applicationSid); throw new Exception("Traversal accepted."); } catch (ArgumentException) { }
try { NtfsIsolation.CreateDirectory(parent, "everyone-site", new SecurityIdentifier(WellKnownSidType.WorldSid, null)); throw new Exception("Everyone SID accepted."); } catch (ArgumentException) { }
try { NtfsIsolation.CreateDirectory(parent, "admin-site", sid); throw new Exception("Privileged app identity accepted."); } catch (ArgumentException) { }
try { NtfsIsolation.CreateDirectory(Path.GetDirectoryName(parent)!, "unsafe-root-site", applicationSid); throw new Exception("Inherited root accepted."); } catch (InvalidOperationException) { }
Console.WriteLine("PASS isolated NTFS ACL, existing target and traversal checks (workspace only)");
var journalId = Guid.NewGuid();
using (var journal = LocalJobJournal.Create(parent, journalId)) {
 await journal.RecordAsync("pool", "starting", CancellationToken.None);
 await journal.RecordAsync("pool", "applied", CancellationToken.None);
}
var journalPath = Path.Combine(parent, "ESCJOB_" + journalId.ToString("N") + ".jsonl");
var journalLines = File.ReadAllLines(journalPath);
if (journalLines.Length != 2 || !journalLines[0].Contains("\"starting\"") || !journalLines[1].Contains("\"applied\"")) throw new Exception("Journal readback failed.");
try { using var duplicate = LocalJobJournal.Create(parent, journalId); throw new Exception("Journal replay accepted."); } catch (IOException) { }
try { using var invalid = LocalJobJournal.Create(Path.GetDirectoryName(parent)!, Guid.NewGuid()); throw new Exception("Unprotected journal root accepted."); } catch (InvalidOperationException) { }
Console.WriteLine("PASS durable journal readback and duplicate replay guard (workspace only)");
var sqlId = Guid.NewGuid();
var rejected = await SqlServerLabProvisioner.CreateAsync(sqlId, "Server=127.0.0.1;User ID=test;Password=test", "long-test-password-123", false);
if (rejected.Outcome != SqlLabOutcome.Rejected || rejected.Stage != "input") throw new Exception("Disposable VM gate failed.");
var remote = await SqlServerLabProvisioner.CreateAsync(sqlId, "Server=192.0.2.1;User ID=test;Password=test", "long-test-password-123", true);
if (remote.Outcome != SqlLabOutcome.Rejected || remote.Stage != "connection") throw new Exception("Remote SQL target accepted.");
var weak = await SqlServerLabProvisioner.CreateAsync(sqlId, "Server=127.0.0.1;User ID=test;Password=test", "short", true);
if (weak.Outcome != SqlLabOutcome.Rejected || weak.Stage != "input") throw new Exception("Weak test password accepted.");
var attached = await SqlServerLabProvisioner.CreateAsync(sqlId, "Server=127.0.0.1;AttachDbFilename=C:\\not-allowed.mdf;User ID=test;Password=test", "long-test-password-123", true);
if (attached.Outcome != SqlLabOutcome.Rejected || attached.Stage != "connection") throw new Exception("AttachDbFilename accepted.");
Console.WriteLine("PASS SQL Server lab gate, remote target and password preflight (no SQL executed)");
var sftpBin = Directory.CreateDirectory(Path.Combine(parent, "OpenSSH Test")).FullName;
var sshdPath = Path.Combine(sftpBin, "sshd.exe");
var serverPath = Path.Combine(sftpBin, "sftp-server.exe");
try
{
    void MustReject(string root)
    {
        try { WindowsSftpAccessAction.BuildSftpCommand(sshdPath, root); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Invalid SFTP configuration accepted.");
    }
    MustReject("files");
    File.WriteAllBytes(serverPath, []);
    var expectedCommand = "\"" + serverPath.Replace('\\', '/') + "\" -d \"/web files\"";
    if (WindowsSftpAccessAction.BuildSftpCommand(sshdPath, "web files") != expectedCommand)
        throw new Exception("Incorrect SFTP executable or start directory.");
    foreach (var invalid in new[] { ".", "../files", "a//b", "a%TEMP%", "a\"b", "a\nb", "a&b" })
        MustReject(invalid);
}
finally
{
    File.Delete(serverPath);
    Directory.Delete(sftpBin);
}
Console.WriteLine("PASS Windows SFTP executable and directory validation");


// The file manager publishes only complete output and never overwrites an existing target.
var archiveRoot = Path.Combine(parent, "file-archive");
Directory.CreateDirectory(archiveRoot);
var fixture = Path.Combine(archiveRoot, "source");
Directory.CreateDirectory(fixture);
Directory.CreateDirectory(Path.Combine(fixture, "empty"));
var binary = new byte[] { 0, 17, 128, 255 };
await ManagedFileArchive.UploadAsync(Path.Combine(fixture, "bytes.bin"), binary, default);
var copy = Path.Combine(archiveRoot, "copy");
await ManagedFileArchive.CopyAsync(fixture, copy, default);
if (!File.ReadAllBytes(Path.Combine(copy, "bytes.bin")).SequenceEqual(binary) ||
    !Directory.Exists(Path.Combine(copy, "empty"))) throw new Exception("Directory copy did not preserve contents.");
var archive = Path.Combine(archiveRoot, "sample.zip");
await ManagedFileArchive.CompressAsync(copy, archive, default);
var extracted = Path.Combine(archiveRoot, "extracted");
await ManagedFileArchive.ExtractAsync(archive, extracted, default);
if (!File.ReadAllBytes(Path.Combine(extracted, "bytes.bin")).SequenceEqual(binary) ||
    !Directory.Exists(Path.Combine(extracted, "empty"))) throw new Exception("ZIP round trip did not preserve contents.");
try
{
    await ManagedFileArchive.UploadAsync(Path.Combine(fixture, "bytes.bin"), new byte[] { 42 }, default);
    throw new Exception("Upload overwrote an existing file.");
}
catch (IOException) when (File.ReadAllBytes(Path.Combine(fixture, "bytes.bin")).SequenceEqual(binary)) { }

foreach (var invalidName in new[] { "../outside.txt", "folder/../../outside.txt", "folder\\outside.txt", "NUL.txt", "payload.txt:ads" })
{
    var rejectedZip = Path.Combine(archiveRoot, Guid.NewGuid().ToString("N") + ".zip");
    using (var zip = System.IO.Compression.ZipFile.Open(rejectedZip, System.IO.Compression.ZipArchiveMode.Create))
        zip.CreateEntry(invalidName);
    var rejectedTarget = Path.Combine(archiveRoot, Guid.NewGuid().ToString("N"));
    try { await ManagedFileArchive.ExtractAsync(rejectedZip, rejectedTarget, default); throw new Exception("Unsafe ZIP was accepted."); }
    catch (InvalidDataException) when (!Directory.Exists(rejectedTarget)) { }
}
var oversizedZip = Path.Combine(archiveRoot, "oversized.zip");
using (var zip = System.IO.Compression.ZipFile.Open(oversizedZip, System.IO.Compression.ZipArchiveMode.Create))
using (var data = zip.CreateEntry("expanded.bin").Open())
{
    var block = new byte[1024 * 1024];
    for (var n = 0; n < 17; n++) data.Write(block);
}
var oversizedTarget = Path.Combine(archiveRoot, "oversized");
try { await ManagedFileArchive.ExtractAsync(oversizedZip, oversizedTarget, default); throw new Exception("Oversized ZIP was accepted."); }
catch (InvalidDataException) when (!Directory.Exists(oversizedTarget)) { }
Console.WriteLine("PASS binary upload, directory copy, ZIP round trip, overwrite protection and unsafe ZIP rejection");
return 0;
