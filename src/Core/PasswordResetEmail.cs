using System.Net;

namespace Esc.Panel.Core;

// Vietnamese plain-text and HTML mail. The link host always comes from configuration (ESC_PANEL_SIGNIN_HTTPS_HOST),
// never from a request header. The token sits in the URL fragment, so it is not sent to the server by the browser
// until the reset page posts it, and does not appear in access logs or Referer headers.
public static class PasswordResetEmail
{
    public sealed record Message(string Subject, string Text, string Html, string Link);

    public static string? Link(string? configuredHost, string token)
    {
        if (configuredHost is null || !PublicPanelSignIn.IsHost(configuredHost) || token.Length != 43 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        return "https://" + configuredHost.ToLowerInvariant() + "/#reset=" + token;
    }

    public static Message Build(string link, string username, int minutes, string panelName = "ESC Hosting Panel")
    {
        var subject = "Đặt lại mật khẩu " + panelName;
        var text = $"Xin chào {username},\r\n\r\nChúng tôi nhận được yêu cầu đặt lại mật khẩu cho tài khoản của bạn.\r\n\r\nMở liên kết sau để đặt mật khẩu mới (có hiệu lực {minutes} phút, chỉ dùng được một lần):\r\n{link}\r\n\r\nNếu bạn không yêu cầu, hãy bỏ qua email này; mật khẩu hiện tại vẫn giữ nguyên. Không chia sẻ liên kết này với bất kỳ ai.\r\n\r\n{panelName}\r\n";
        var u = WebUtility.HtmlEncode(username); var l = WebUtility.HtmlEncode(link); var p = WebUtility.HtmlEncode(panelName);
        var html = $"<!doctype html><html lang=\"vi\"><body style=\"font-family:Segoe UI,Arial,sans-serif;color:#1f2933\"><p>Xin chào <strong>{u}</strong>,</p><p>Chúng tôi nhận được yêu cầu đặt lại mật khẩu cho tài khoản của bạn.</p><p><a href=\"{l}\" style=\"display:inline-block;padding:10px 18px;background:#2563eb;color:#fff;text-decoration:none;border-radius:4px\">Đặt mật khẩu mới</a></p><p>Liên kết có hiệu lực <strong>{minutes} phút</strong> và chỉ dùng được một lần. Nếu nút không mở được, sao chép địa chỉ này vào trình duyệt:<br><span style=\"word-break:break-all\">{l}</span></p><p>Nếu bạn không yêu cầu, hãy bỏ qua email này; mật khẩu hiện tại vẫn giữ nguyên. Không chia sẻ liên kết này với bất kỳ ai.</p><p style=\"color:#6b7280\">{p}</p></body></html>";
        return new(subject, text, html, link);
    }

    public static Message BuildTest(string panelName = "ESC Hosting Panel") => new(
        "Email thử từ " + panelName,
        "Đây là email thử. Cài đặt SMTP của " + panelName + " hoạt động.\r\n",
        "<!doctype html><html lang=\"vi\"><body><p>Đây là email thử. Cài đặt SMTP của <strong>" + WebUtility.HtmlEncode(panelName) + "</strong> hoạt động.</p></body></html>",
        "");
}
