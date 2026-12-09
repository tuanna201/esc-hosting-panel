using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Esc.Panel.Data;

public sealed class DatabaseSecretProtector : IDisposable
{
    private readonly byte[] key;
    public ushort KeyVersion { get; }
    private bool disposed;

    public DatabaseSecretProtector(byte[] encryptionKey, ushort keyVersion)
    {
        if (encryptionKey is not { Length: 32 } || keyVersion == 0) throw new ArgumentException("Invalid database secret key.");
        key = (byte[])encryptionKey.Clone();
        KeyVersion = keyVersion;
    }

    public byte[] Protect(Guid databaseId, ReadOnlySpan<byte> secret)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (databaseId == Guid.Empty || secret.Length is < 12 or > 128) throw new ArgumentException("Invalid database secret.");
        var output = new byte[28 + secret.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0,12));
        using var aes = new AesGcm(key,16);
        aes.Encrypt(output.AsSpan(0,12), secret, output.AsSpan(28), output.AsSpan(12,16), Aad(databaseId));
        return output;
    }

    public byte[] Unprotect(Guid databaseId, ReadOnlySpan<byte> encrypted, ushort version)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (databaseId == Guid.Empty || version != KeyVersion || encrypted.Length is < 40 or > 156) throw new CryptographicException();
        var clear = new byte[encrypted.Length-28];
        try {
            using var aes = new AesGcm(key,16);
            aes.Decrypt(encrypted.Slice(0,12), encrypted.Slice(28), encrypted.Slice(12,16), clear, Aad(databaseId));
            return clear;
        } catch { CryptographicOperations.ZeroMemory(clear); throw; }
    }

    private byte[] Aad(Guid id) { var data=new byte[18]; id.TryWriteBytes(data); BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16),KeyVersion); return data; }
    public void Dispose(){ if(disposed)return; CryptographicOperations.ZeroMemory(key); disposed=true; }
}
