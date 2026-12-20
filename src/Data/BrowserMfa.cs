using System.Security.Cryptography;

namespace Esc.Panel.Data;

// One short-lived browser proof per account. Recycling the worker forgets all proofs.
public sealed class BrowserMfa(TimeProvider clock)
{
    public const string Cookie = "__Host-esc-mfa";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private sealed record Grant(byte[] Digest, long Counter, DateTime Enrollment, DateTimeOffset End);
    private readonly Dictionary<Guid, Grant> grants = new();

    public (string Value, DateTimeOffset End) Remember(Guid id, long counter, DateTime enrollment)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        lock (grants)
        {
            var now = clock.GetUtcNow();
            foreach (var key in grants.Where(x => x.Value.End <= now).Select(x => x.Key).ToArray())
                grants.Remove(key);
            var end = now + Lifetime;
            grants[id] = new(SHA256.HashData(bytes), counter, enrollment, end);
            return (Convert.ToHexString(bytes), end);
        }
    }

    public bool Matches(Guid id, string? value, long counter, DateTime enrollment)
    {
        if (value is not { Length: 64 } || !value.All(Uri.IsHexDigit)) return false;
        lock (grants)
            return grants.TryGetValue(id, out var grant) && grant.End > clock.GetUtcNow()
                && grant.Counter == counter && grant.Enrollment == enrollment
                && CryptographicOperations.FixedTimeEquals(grant.Digest, SHA256.HashData(Convert.FromHexString(value)));
    }

    public void Forget(Guid id) { lock (grants) grants.Remove(id); }
}
