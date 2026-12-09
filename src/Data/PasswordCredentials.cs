using Microsoft.AspNetCore.Identity;
namespace Esc.Panel.Data;
// Password hashes only; user enrollment and login are not yet wired into the API.
public sealed class PasswordCredentials
{
    private readonly PasswordHasher<object> hasher = new();
    private static readonly object UserMarker = new();
    public string Hash(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 12 || password.Length > 1024) throw new ArgumentException("Password must contain 12–1024 characters.", nameof(password));
        return hasher.HashPassword(UserMarker, password);
    }
    public PasswordVerificationResult Verify(string? encodedHash, string? password)
    {
        if (string.IsNullOrEmpty(encodedHash) || string.IsNullOrEmpty(password) || encodedHash.Length > 1024 || password.Length > 1024) return PasswordVerificationResult.Failed;
        try { return hasher.VerifyHashedPassword(UserMarker, encodedHash, password); }
        catch (FormatException) { return PasswordVerificationResult.Failed; }
        catch (System.Security.Cryptography.CryptographicException) { return PasswordVerificationResult.Failed; }
    }
}
