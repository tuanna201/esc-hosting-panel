using System.Text;

namespace Esc.Panel.Core;

// Contact details of a customer or reseller account. Plain text only: the panel UI escapes it on output,
// and this type rejects control characters so nothing odd reaches logs, exports or e-mail headers.
public sealed record ContactProfile(string ContactName, string Email, string? Company, string? Phone, string? Address,
    string? City, string? StateProvince, string? PostalCode, string? Country, string? ExtraInfo, string? OwnerDescription)
{
    public static ContactProfile Normalize(ContactProfile input)
    {
        var name = Required(input.ContactName, 200, false);
        var email = Required(input.Email, 254, false);
        if (!ValidEmail(email)) throw new ArgumentException("Invalid e-mail address.");
        var phone = Optional(input.Phone, 40, false);
        if (phone is not null && !phone.All(c => char.IsAsciiDigit(c) || c is ' ' or '+' or '-' or '.' or '(' or ')')) throw new ArgumentException("Invalid phone number.");
        var country = Optional(input.Country, 2, false)?.ToUpperInvariant();
        if (country is not null && !(country.Length == 2 && country.All(char.IsAsciiLetterUpper))) throw new ArgumentException("Invalid country.");
        return new(name, email, Optional(input.Company, 200, false), phone, Optional(input.Address, 300, true),
            Optional(input.City, 100, false), Optional(input.StateProvince, 100, false), Optional(input.PostalCode, 20, false), country,
            Optional(input.ExtraInfo, 2000, true), Optional(input.OwnerDescription, 2000, true));
    }

    public static bool ValidEmail(string value)
    {
        if (value.Length is 0 or > 254 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';' or '"')) return false;
        var at = value.IndexOf('@');
        if (at < 1 || at != value.LastIndexOf('@') || at > 64) return false;
        var domain = value[(at + 1)..];
        if (domain.Length < 3 || domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..") || !domain.Contains('.')) return false;
        return domain.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
    }

    private static string Required(string? value, int max, bool multiline) =>
        Optional(value, max, multiline) ?? throw new ArgumentException("Required contact field is empty.");

    private static string? Optional(string? value, int max, bool multiline)
    {
        if (value is null) return null;
        var text = multiline ? value.Replace("\r\n", "\n").Replace('\r', '\n').Trim() : value.Trim();
        if (text.Length == 0) return null;
        if (text.Length > max) throw new ArgumentException("Contact field too long.");
        foreach (var c in text)
            if (char.IsControl(c) && !(multiline && c == '\n')) throw new ArgumentException("Control characters are not allowed.");
        return text;
    }
}
