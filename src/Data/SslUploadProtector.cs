using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Esc.Panel.Data;

// AES-256-GCM seal for the transient uploaded certificate bundle. The order id is bound as associated data, so a blob cannot be moved
// to another order. Layout: nonce(12) | tag(16) | ciphertext(passwordLength(2) | password | pfx).
public sealed class SslUploadProtector : IDisposable
{
    public const int MaxPayload = 66000;
    private readonly byte[] key;
    public ushort KeyVersion { get; }

    public SslUploadProtector(byte[] encryptionKey, ushort keyVersion)
    {
        if (encryptionKey is not { Length: 32 } || keyVersion == 0) throw new ArgumentException("Invalid certificate upload key.");
        key = (byte[])encryptionKey.Clone();
        KeyVersion = keyVersion;
    }

    public byte[] Seal(Guid orderId, ReadOnlySpan<byte> pfx, string password)
    {
        var pw = System.Text.Encoding.UTF8.GetBytes(password);
        if (orderId == Guid.Empty || pfx.Length is 0 or > 65536 || pw.Length is 0 or > 1024) throw new ArgumentException("Invalid certificate bundle.");
        var plain = new byte[2 + pw.Length + pfx.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)pw.Length);
        pw.CopyTo(plain, 2);
        pfx.CopyTo(plain.AsSpan(2 + pw.Length));
        var result = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16), Aad(orderId));
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(pw); }
    }

    public (byte[] Pfx, string Password) Open(Guid orderId, ReadOnlySpan<byte> sealedSecret, ushort keyVersion)
    {
        if (orderId == Guid.Empty || keyVersion != KeyVersion || sealedSecret.Length is < 31 or > MaxPayload + 28) throw new CryptographicException("Unknown certificate bundle format.");
        var plain = new byte[sealedSecret.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(sealedSecret[..12], sealedSecret[28..], sealedSecret.Slice(12, 16), plain, Aad(orderId));
            var length = BinaryPrimitives.ReadUInt16BigEndian(plain);
            if (length == 0 || 2 + length >= plain.Length) throw new CryptographicException("Corrupt certificate bundle.");
            return (plain[(2 + length)..], System.Text.Encoding.UTF8.GetString(plain, 2, length));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private byte[] Aad(Guid orderId)
    {
        var data = new byte[18];
        orderId.TryWriteBytes(data);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16), KeyVersion);
        return data;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
