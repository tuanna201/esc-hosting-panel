namespace Esc.Panel.Core;

/// <summary>
/// Rules for the database users of one website (Plesk "Database users"). Shared by the API, the data layer and the
/// Agent so every layer refuses the same labels, identities and access levels.
/// A user has a friendly <em>label</em> (what the customer sees) and an engine identity derived from its id, so a label
/// can never collide with another customer's login and the Agent never accepts a name it did not derive itself.
/// </summary>
public static class DatabaseUserPolicy
{
    public const int MaxLabelLength = 32;
    public const int MaxUsersPerSite = 50;
    public const int MaxGrantsPerUser = 20;
    public const string Full = "full";
    public const string Read = "read";

    private static readonly HashSet<string> ReservedLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "root","admin","administrator","sa","dbo","guest","system","mysql","mariadb","sys","public","information_schema","performance_schema"
    };

    /// <summary>3–32 characters, starts with a letter, then letters, digits, '-' or '_'; reserved names are refused.</summary>
    public static bool ValidLabel(string? value) =>
        value is { Length: >= 3 and <= MaxLabelLength } && char.IsAsciiLetter(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && !ReservedLabels.Contains(value);

    public static bool ValidAccess(string? value) => value is Full or Read;
    public static bool ValidEngine(string? value) => value is "sqlserver" or "mysql" or "mariadb";

    /// <summary>The login the engine really has: "escx_" + the user id (32 hex characters). Never typed by a person.</summary>
    public static string LoginFor(Guid userId) => "escx_" + userId.ToString("N");

    /// <summary>The database name the panel gives every database: "escd_" + its id.</summary>
    public static string DatabaseNameFor(Guid databaseId) => "escd_" + databaseId.ToString("N");

    public static bool IsManagedLogin(string? value) => IsPrefixed(value, "escx_");
    public static bool IsManagedDatabase(string? value) => IsPrefixed(value, "escd_");

    private static bool IsPrefixed(string? value, string prefix) =>
        value is { Length: 37 } && value.StartsWith(prefix, StringComparison.Ordinal) &&
        value.AsSpan(5).ToString().All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>True when the login really is the one derived from this user id.</summary>
    public static bool LoginMatches(Guid userId, string? login) => login is not null && login == LoginFor(userId);

    /// <summary>Operation kinds the panel queues for the Agent.</summary>
    public static bool ValidOperationKind(string? kind) => kind is "create" or "sync" or "password" or "drop";
}
