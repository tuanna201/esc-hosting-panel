using System.Net;
using System.Net.Mail;
using System.Text;

namespace Esc.Panel.Data;

public sealed record MailSettings(string Host, int Port, string TlsMode, string? Username, string? Password, string FromAddress, string? FromName)
{
    public static bool ValidHost(string? host) => host is { Length: >= 1 and <= 255 } && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']') && !host.StartsWith('-');
    public static bool ValidAddress(string? value) =>
        value is { Length: >= 3 and <= 254 } && value.All(c => c > ' ' && c < 127 && c != ',' && c != ';' && c != '<' && c != '>') &&
        MailAddress.TryCreate(value, out var a) && a.Address == value && a.Host.Contains('.');
    public string? Validate()
    {
        if (!ValidHost(Host)) return "host";
        if (Port is < 1 or > 65535) return "port";
        if (TlsMode is not ("starttls" or "none")) return "tls";
        if (!ValidAddress(FromAddress)) return "from";
        if (FromName is { Length: > 100 } || (FromName?.Any(char.IsControl) ?? false)) return "fromName";
        if (Username is { Length: > 255 } || (Username?.Any(char.IsControl) ?? false)) return "username";
        // Never send a password over an unencrypted connection.
        if (TlsMode == "none" && !string.IsNullOrEmpty(Username)) return "tls";
        return null;
    }
}

public interface IMailSender
{
    Task SendAsync(MailSettings settings, string to, string subject, string text, string html, CancellationToken token);
}

// STARTTLS (port 587) or plain (no login, relay on a trusted network). Implicit TLS on 465 is not supported by SmtpClient.
public sealed class SmtpMailSender : IMailSender
{
    public async Task SendAsync(MailSettings settings, string to, string subject, string text, string html, CancellationToken token)
    {
        if (settings.Validate() is { } bad) throw new ArgumentException("Invalid mail settings: " + bad);
        if (!MailSettings.ValidAddress(to) || subject.Any(char.IsControl)) throw new ArgumentException("Invalid recipient.");
        using var message = new MailMessage { From = new MailAddress(settings.FromAddress, settings.FromName, Encoding.UTF8), Subject = subject, SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8 };
        message.To.Add(to);
        message.Body = text;
        message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, Encoding.UTF8, "text/html"));
        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = settings.TlsMode == "starttls", UseDefaultCredentials = false, Timeout = 20000 };
        if (!string.IsNullOrEmpty(settings.Username)) client.Credentials = new NetworkCredential(settings.Username, settings.Password ?? "");
        await client.SendMailAsync(message, token);
    }
}
