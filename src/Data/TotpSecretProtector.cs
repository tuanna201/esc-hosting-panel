using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Esc.Panel.Data;

// A dedicated externally managed key; never reuse the JWT signing key.
// Bind ciphertext to account and key version to prevent swapping between accounts.
public sealed class TotpSecretProtector : IDisposable
{
    private readonly byte[] key;
    public ushort KeyVersion { get; }
    private bool disposed;

    public TotpSecretProtector(byte[] encryptionKey, ushort keyVersion)
    {
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != 32 || keyVersion == 0) throw new ArgumentException("Invalid MFA encryption key configuration.");
        key = (byte[])encryptionKey.Clone();
        KeyVersion = keyVersion;
    }

    private byte[] AssociatedData(Guid accountId)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("Invalid account ID.");
        var data = new byte[18];
        accountId.TryWriteBytes(data);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16), KeyVersion);
        return data;
    }

    public byte[] Protect(Guid accountId, ReadOnlySpan<byte> secret)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (secret.Length != 20) throw new ArgumentException("Invalid TOTP secret.");
        // Format: nonce (12), authentication tag (16), ciphertext (20).
        var result = new byte[48];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(0, 12), secret, result.AsSpan(28), result.AsSpan(12, 16), AssociatedData(accountId));
        return result;
    }

    public byte[] Unprotect(Guid accountId, ReadOnlySpan<byte> encrypted, ushort keyVersion)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (encrypted.Length != 48 || keyVersion != KeyVersion) throw new CryptographicException("Unknown MFA ciphertext format or key version.");
        var secret = new byte[20];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(encrypted.Slice(0, 12), encrypted.Slice(28), encrypted.Slice(12, 16), secret, AssociatedData(accountId));
            return secret;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(key);
        disposed = true;
    }
}
