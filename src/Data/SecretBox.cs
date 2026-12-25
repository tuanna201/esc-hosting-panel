using System.Security.Cryptography;
using System.Text;

namespace Esc.Panel.Data;

// AES-256-GCM for small configuration secrets (SMTP password). The purpose string is authenticated, so a value
// encrypted for one setting cannot be moved to another. The key comes from ESC_PANEL_SETTINGS_KEY, or is derived
// (HKDF) from the MFA key, which already has to be provisioned for production sign-in.
public sealed class SecretBox
{
    private readonly byte[] key;
    public SecretBox(byte[] key)
    {
        if (key is not { Length: 32 }) throw new ArgumentException("Invalid settings key.");
        this.key = (byte[])key.Clone();
    }

    public static SecretBox FromMasterKey(byte[] master) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, info: Encoding.ASCII.GetBytes("esc-panel/settings-secret/v1")));

    public byte[] Protect(string purpose, string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var result = new byte[28 + data.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(0, 12), data, result.AsSpan(28), result.AsSpan(12, 16), Encoding.ASCII.GetBytes(purpose));
        CryptographicOperations.ZeroMemory(data);
        return result;
    }

    public string? Unprotect(string purpose, ReadOnlySpan<byte> encrypted)
    {
        if (encrypted.Length < 29) return null;
        var plain = new byte[encrypted.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(encrypted[..12], encrypted[28..], encrypted.Slice(12, 16), plain, Encoding.ASCII.GetBytes(purpose));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
