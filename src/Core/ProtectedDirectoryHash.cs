using System;
using System.Security.Cryptography;
using System.Text;

namespace Esc.Panel.Core;

/// <summary>
/// Salted PBKDF2-SHA256 password hashes for password-protected website directories.
/// This file is compiled twice: into Core (the panel hashes a password the moment it arrives and keeps only the hash)
/// and, as a linked source file, into the IIS module that verifies visitors on the website server.
/// It therefore sticks to APIs that exist in both .NET 10 and .NET Framework 4.8.
/// Stored form: <c>pbkdf2-sha256$ITERATIONS$SALT_BASE64$HASH_BASE64</c>.
/// </summary>
public static class ProtectedDirectoryHash
{
    public const int Iterations = 210000;
    public const int MinStoredIterations = 10000;
    public const int MaxStoredIterations = 1000000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Prefix = "pbkdf2-sha256$";

    public static string Hash(string password)
    {
        if (password is null) throw new ArgumentNullException(nameof(password));
        var salt = new byte[SaltBytes];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(salt);
        var hash = Derive(password, salt, Iterations);
        return Prefix + Iterations + "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
    }

    /// <summary>True only for a well-formed stored hash with sane parameters; used to refuse tampered input before it reaches the website server.</summary>
    public static bool IsWellFormed(string? stored) => TryParse(stored, out _, out _, out _);

    public static bool Verify(string? password, string? stored)
    {
        if (password is null || !TryParse(stored, out var iterations, out var salt, out var expected)) return false;
        return FixedEquals(Derive(password, salt, iterations), expected);
    }

    private static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] hash)
    {
        iterations = 0; salt = Array.Empty<byte>(); hash = Array.Empty<byte>();
        if (stored is null || stored.Length > 200 || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = stored.Substring(Prefix.Length).Split('$');
        if (parts.Length != 3 || !int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out iterations)) return false;
        if (iterations < MinStoredIterations || iterations > MaxStoredIterations) return false;
        try { salt = Convert.FromBase64String(parts[1]); hash = Convert.FromBase64String(parts[2]); }
        catch (FormatException) { return false; }
        return salt.Length == SaltBytes && hash.Length == HashBytes;
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256))
            return kdf.GetBytes(HashBytes);
    }

    public static bool FixedEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        var diff = 0;
        for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }
}
