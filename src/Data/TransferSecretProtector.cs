using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Esc.Panel.Data;

public sealed class TransferSecretProtector : IDisposable
{
    private readonly byte[] key;
    public ushort KeyVersion { get; }
    private bool disposed;

    public TransferSecretProtector(byte[] encryptionKey, ushort keyVersion)
    {
        ArgumentNullException.ThrowIfNull(encryptionKey);
        if (encryptionKey.Length != 32 || keyVersion == 0) throw new ArgumentException("Invalid transfer secret key.");
        key = (byte[])encryptionKey.Clone();
        KeyVersion = keyVersion;
    }

    public byte[] Protect(Guid accessId, ReadOnlySpan<byte> secret)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (accessId == Guid.Empty || secret.Length is < 12 or > 128) throw new ArgumentException("Invalid transfer secret.");
        var result = new byte[28 + secret.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(0, 12), secret, result.AsSpan(28), result.AsSpan(12, 16), AssociatedData(accessId));
        return result;
    }

    public byte[] Unprotect(Guid accessId, ReadOnlySpan<byte> encrypted, ushort keyVersion)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (accessId == Guid.Empty || keyVersion != KeyVersion || encrypted.Length is < 40 or > 156)
            throw new CryptographicException("Unknown transfer secret format.");
        var clear = new byte[encrypted.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(encrypted.Slice(0, 12), encrypted.Slice(28), encrypted.Slice(12, 16), clear, AssociatedData(accessId));
            return clear;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(clear);
            throw;
        }
    }

    private byte[] AssociatedData(Guid accessId)
    {
        var data = new byte[18];
        accessId.TryWriteBytes(data);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(16), KeyVersion);
        return data;
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(key);
        disposed = true;
    }
}
