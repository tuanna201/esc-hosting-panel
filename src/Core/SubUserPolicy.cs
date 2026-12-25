namespace Esc.Panel.Core;

// Access levels for customer sub-users (extra logins of one customer, same tenant). Owners have no level (null) and are never restricted here.
//   readonly : may look at everything the customer can, may not change anything (any non-GET/HEAD under /api/v1/ except sign-in/out under /api/v1/auth/).
//   manager  : may do everything the customer can except manage sub-users.
public static class SubUserPolicy
{
    public const string ReadOnly = "readonly";
    public const string Manager = "manager";
    public const int MaxPerOwner = 10;

    public static bool ValidLevel(string? level) => level is ReadOnly or Manager;

    public static bool Blocks(string? level, string method, string path)
    {
        if (level is null) return false;
        if (!ValidLevel(level)) return true; // unknown level: fail closed
        var p = (path ?? "").ToLowerInvariant();
        var write = !(method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase));
        if (IsSubUserPath(p)) return true; // owners only, even to read
        if (level == ReadOnly) return write && p.StartsWith("/api/", StringComparison.Ordinal) && !p.StartsWith("/api/v1/auth/", StringComparison.Ordinal);
        return false;
    }

    public static bool IsSubUserPath(string lowerPath) => lowerPath.Contains("/sub-users", StringComparison.Ordinal) && lowerPath.StartsWith("/api/v1/tenants/", StringComparison.Ordinal);

    public static bool ValidUsername(string? u) => u is { Length: >= 3 and <= 64 } && u.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');
}
