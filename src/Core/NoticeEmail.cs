using System.Net;

namespace Esc.Panel.Core;

// Plain announcement mail from the administrator to customers (docs/customer-notices.md). The text is typed by the
// administrator only; it is sent as plain text and as HTML-encoded paragraphs, never interpreted as markup or links.
public static class NoticeEmail
{
    public const int MaxRecipients = 200, MaxSubject = 120, MaxBody = 5000;
    public sealed record Message(string Subject, string Text, string Html);

    public static string? Validate(string? subject, string? body)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > MaxSubject || subject.Any(char.IsControl)) return "subject";
        if (string.IsNullOrWhiteSpace(body) || body.Length > MaxBody || body.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return "body";
        return null;
    }

    public static Message Build(string subject, string body, string panelName = "ESC Hosting Panel")
    {
        var clean = body.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var text = clean.Replace("\n", "\r\n") + "\r\n\r\n--\r\n" + panelName + "\r\n";
        var paragraphs = clean.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(p => "<p>" + WebUtility.HtmlEncode(p.Trim()).Replace("\n", "<br>") + "</p>");
        var html = "<!doctype html><html lang=\"vi\"><body style=\"font-family:Segoe UI,Arial,sans-serif;color:#1f2933\">" + string.Concat(paragraphs)
            + "<p style=\"color:#6b7280\">" + WebUtility.HtmlEncode(panelName) + "</p></body></html>";
        return new(subject.Trim(), text, html);
    }
}
