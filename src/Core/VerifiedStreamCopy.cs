using System.Security.Cryptography;

namespace Esc.Panel.Core;

public static class VerifiedStreamCopy
{
    // Copies exactly expectedBytes and proves the SHA-256 before the caller publishes the file.
    // Extra bytes, a short stream or a hash mismatch all raise InvalidDataException.
    public static async Task CopyAsync(Stream input, Stream output, long expectedBytes, string expectedSha256Hex, CancellationToken token)
    {
        if (expectedBytes < 1 || expectedSha256Hex is not { Length: 64 } || !expectedSha256Hex.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid transfer proof.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[256 * 1024];
        long total = 0;
        while (true)
        {
            var wanted = (int)Math.Min(buffer.Length, expectedBytes - total + 1);
            var read = await input.ReadAsync(buffer.AsMemory(0, wanted), token);
            if (read == 0) break;
            total += read;
            if (total > expectedBytes) throw new InvalidDataException("Transfer is larger than announced.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (total != expectedBytes) throw new InvalidDataException("Transfer is shorter than announced.");
        var actual = Convert.ToHexString(hash.GetHashAndReset());
        if (!string.Equals(actual, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Transfer checksum mismatch.");
    }
}
