using System.Security.Cryptography;
using System.Text;

namespace Esc.Panel.Agent;

internal static class AcmeAccountKeyStore
{
    private static readonly byte[] Entropy = SHA256.HashData(Encoding.UTF8.GetBytes("ESC Hosting Panel ACME staging account key v1"));

    internal static string? Load(string path)
    {
        var file = ValidatePath(path, requireExisting: false);
        if (!file.Exists) return null;
        if (file.Length is <= 0 or > 65536) throw new InvalidOperationException("Invalid protected ACME account key.");
        byte[] protectedBytes = File.ReadAllBytes(file.FullName);
        byte[] clear = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
        try
        {
            var pem = new UTF8Encoding(false, true).GetString(clear);
            if (string.IsNullOrWhiteSpace(pem) || pem.Length > 32768) throw new InvalidOperationException("Invalid protected ACME account key.");
            return pem;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static void SaveNew(string path, string pem)
    {
        if (string.IsNullOrWhiteSpace(pem) || pem.Length > 32768) throw new ArgumentException("Invalid ACME account key.");
        var file = ValidatePath(path, requireExisting: false);
        if (file.Exists) return;
        var clear = Encoding.UTF8.GetBytes(pem);
        byte[]? protectedBytes = null;
        string? temp = null;
        try
        {
            protectedBytes = ProtectedData.Protect(clear, Entropy, DataProtectionScope.LocalMachine);
            temp = file.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(protectedBytes);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temp, file.FullName, overwrite: false); temp = null; }
            catch (IOException) when (File.Exists(file.FullName)) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            if (temp is not null) try { File.Delete(temp); } catch { }
        }
    }

    private static FileInfo ValidatePath(string path, bool requireExisting)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Absolute protected ACME key path required.");
        var file = new FileInfo(Path.GetFullPath(path));
        var directory = file.Directory ?? throw new InvalidOperationException("Protected ACME key directory required.");
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Protected ACME key directory is unavailable.");
        for (var parent = directory.Parent; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Protected ACME key path contains a reparse point.");
        if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Protected ACME key file is invalid.");
        if (requireExisting && !file.Exists) throw new InvalidOperationException("Protected ACME key file is missing.");
        return file;
    }
}
