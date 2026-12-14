using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Esc.Panel.Core;

// RFC 4226/6238 compatible authenticator codes: SHA-1, six digits, 30-second step.
// The caller must atomically consume the returned counter to prevent replay.
public static class TotpAuthenticator
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] CreateSecret() => RandomNumberGenerator.GetBytes(20);

    public static string EncodeSecret(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != 20) throw new ArgumentException("Expected a 160-bit secret.", nameof(secret));
        var output = new StringBuilder(32);
        int buffer = 0, bits = 0;
        foreach (byte value in secret)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                output.Append(Alphabet[(buffer >> bits) & 31]);
            }
            buffer &= (1 << bits) - 1;
        }
        return output.ToString();
    }

    public static long? FindMatchingCounter(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long lastAcceptedCounter)
    {
        if (secret.Length != 20 || code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return null;
        long current = now.ToUnixTimeSeconds() / 30;
        if (now.ToUnixTimeSeconds() < 0) return null;
        byte[] supplied = Encoding.ASCII.GetBytes(code);
        long? match = null;
        // Check the adjacent steps for limited clock drift. Prefer the newest match.
        for (long counter = Math.Max(0, current - 1); counter <= current + 1; counter++)
        {
            string expected = GenerateCode(secret, counter);
            bool equal = CryptographicOperations.FixedTimeEquals(supplied, Encoding.ASCII.GetBytes(expected));
            if (equal && counter > lastAcceptedCounter) match = counter;
        }
        return match;
    }

    public static string GenerateCode(ReadOnlySpan<byte> secret, long counter)
    {
        if (secret.Length != 20 || counter < 0) throw new ArgumentException("Invalid TOTP parameters.");
        Span<byte> message = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, counter);
        Span<byte> digest = stackalloc byte[20];
        HMACSHA1.HashData(secret, message, digest);
        int offset = digest[19] & 15;
        uint value = BinaryPrimitives.ReadUInt32BigEndian(digest.Slice(offset, 4)) & 0x7FFFFFFFu;
        CryptographicOperations.ZeroMemory(digest);
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }
}
