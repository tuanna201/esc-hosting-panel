using System.Net;

namespace Esc.Panel.Core;

// Pure rules for the scheduled-task manager, shared by the API validation and the tests.
// Schedule kinds: interval "N" minutes (5..1440), hourly "M" (0..59), daily "HH:mm" are always available;
// weekly "D HH:mm" (D 0=Sunday..6) and monthly "D HH:mm" (D 1..28) need the task-manager switch because the Agent must create those triggers.
public static class ScheduledTaskRules
{
    public const int MaxRunsListed = 50;
    public const int MaxRunsKept = 200;

    public static bool ValidSchedule(string? kind, string? value, bool extended)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
        switch (kind)
        {
            case "hourly": return int.TryParse(value, out var minute) && minute is >= 0 and <= 59;
            case "daily": return TimeOnly.TryParseExact(value, "HH:mm", out _);
            case "interval": return int.TryParse(value, out var interval) && interval is >= 5 and <= 1440;
            case "weekly" or "monthly":
                if (!extended) return false;
                var parts = value.Split(' ');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var day) || !TimeOnly.TryParseExact(parts[1], "HH:mm", out _)) return false;
                return kind == "weekly" ? day is >= 0 and <= 6 : day is >= 1 and <= 28;
            default: return false;
        }
    }

    public static bool ValidNotifyEmail(string? email) => email is null || (email.Length <= 254 && ContactProfile.ValidEmail(email));

    // A task finished in error when it exited with anything but 0 (Windows Task Scheduler result code).
    public static string StatusOf(int exitCode) => exitCode == 0 ? "success" : "failed";

    public static (string Subject, string Text, string Html) FailureMail(string taskName, string hostname, int exitCode, DateTime runUtc, string panelName = "ESC Hosting Panel")
    {
        var when = runUtc.ToString("yyyy-MM-dd HH:mm") + " UTC";
        var subject = "Tác vụ định kỳ lỗi: " + Clean(taskName) + " (" + Clean(hostname) + ")";
        var text = $"Tác vụ định kỳ \"{Clean(taskName)}\" của website {Clean(hostname)} đã kết thúc với lỗi (mã {exitCode}) lúc {when}.\r\n\r\nVào {panelName} > Tác vụ định kỳ để xem nhật ký chạy và chạy lại tác vụ.\r\n";
        var html = $"<!doctype html><html lang=\"vi\"><body style=\"font-family:Segoe UI,Arial,sans-serif;color:#1f2933\"><p>Tác vụ định kỳ <strong>{WebUtility.HtmlEncode(Clean(taskName))}</strong> của website <strong>{WebUtility.HtmlEncode(Clean(hostname))}</strong> đã kết thúc với lỗi (mã {exitCode}) lúc {when}.</p><p>Vào {WebUtility.HtmlEncode(panelName)} &gt; Tác vụ định kỳ để xem nhật ký chạy và chạy lại tác vụ.</p></body></html>";
        return (subject, text, html);
    }

    private static string Clean(string value) => new(value.Where(c => !char.IsControl(c)).Take(120).ToArray());
}
