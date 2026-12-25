using System.Text;
using Esc.Panel.Core;

internal static class WebLogTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL web-logs " + name); }

    private static MemoryStream Log(int lines, string prefix = "2026-12-25 10:00:00 GET /a?x=1&y=2 200 ")
    {
        var sb = new StringBuilder("#Software: Microsoft Internet Information Services 10.0\n#Fields: date time cs-method\n");
        for (var i = 0; i < lines; i++) sb.Append(prefix).Append(i).Append('\n');
        return new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static void Run()
    {
        // Only IIS log file names inside the site's own folder are accepted.
        foreach (var good in new[] { "u_ex261225.log", "U_EX26122501.log", "u_in261225.log", "u_nc261225.log" })
            Check(WebLogs.IsValidFileName(good), "accept " + good);
        foreach (var bad in new[] { null, "", "web.config", "../u_ex261225.log", "..\\u_ex261225.log", "u_ex261225.log ", "u_ex261225.log:stream", "sub/u_ex261225.log",
            "C:\\u_ex261225.log", "u_ex26.log", "u_ex261225.txt", "u_ex261225.log\0", "CON", new string('a', 60) + ".log", "u_ex261225.log.zip" })
            Check(!WebLogs.IsValidFileName(bad), "reject " + (bad ?? "null"));

        foreach (var good in new[] { "tail", "from:0", "from:123456", "before:99" })
            Check(WebLogs.IsValidRange(good), "range " + good);
        foreach (var bad in new[] { null, "", "TAIL", "from:", "from:-1", "from:1.5", "before:abc", "from:1234567890123456", "tail;", "from:1 " })
            Check(!WebLogs.IsValidRange(bad), "bad range " + (bad ?? "null"));
        Check(WebLogs.TryParseRange("tail", out var back, out var off) && back && off == long.MaxValue, "parse tail");
        Check(WebLogs.TryParseRange("from:42", out back, out off) && !back && off == 42, "parse from");
        Check(WebLogs.TryParseRange("before:7", out back, out off) && back && off == 7, "parse before");
        Check(!WebLogs.TryParseRange("nope", out _, out _), "parse bad");
        Check(WebLogs.IsLogKind("logs-list") && WebLogs.IsLogKind("logs-read") && !WebLogs.IsLogKind("read") && !WebLogs.IsLogKind(null), "kinds");
        Check(!FileOperationLimits.IsExtended("logs-list"), "log kinds are not file-manager kinds");

        // A short log comes back whole.
        using (var small = Log(5))
        {
            var chunk = WebLogs.ReadChunk(small, true, long.MaxValue);
            Check(chunk.Start == 0 && chunk.End == small.Length && !chunk.HasOlder && !chunk.HasNewer && chunk.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 7, "small tail");
        }

        // A large log is paged backwards from the end and forwards from the start, always on line boundaries, without gaps or overlap.
        using (var big = Log(20_000))
        {
            var size = big.Length;
            Check(size > WebLogs.ChunkBytes * 3, "big enough");
            var tail = WebLogs.ReadChunk(big, true, long.MaxValue);
            Check(tail.End == size && tail.HasOlder && !tail.HasNewer && Encoding.UTF8.GetByteCount(tail.Text) <= WebLogs.ChunkBytes, "tail window");
            Check(tail.Text.EndsWith("19999\n", StringComparison.Ordinal) && tail.Text.StartsWith("2026-12-25", StringComparison.Ordinal), "tail whole lines");
            var older = WebLogs.ReadChunk(big, true, tail.Start);
            Check(older.End == tail.Start && older.HasNewer && older.Text.StartsWith("2026-12-25", StringComparison.Ordinal) || older.Start == 0, "older page");

            long position = 0; var total = 0L; var seen = 0; var guard = 0;
            while (guard++ < 100)
            {
                var page = WebLogs.ReadChunk(big, false, position);
                Check(page.Start == position, "forward start " + position);
                Check(page.End > page.Start, "forward progress");
                Check(page.Text.EndsWith('\n'), "forward ends on a line");
                total += Encoding.UTF8.GetByteCount(page.Text);
                seen += page.Text.Count(c => c == '\n');
                position = page.End;
                if (!page.HasNewer) break;
            }
            Check(position == size && total == size, "forward covers the file exactly");
            Check(seen == 20_002, "forward counts every line");

            // Backwards paging reaches the start, and nothing is returned twice.
            var end = size; var backTotal = 0L; guard = 0;
            while (end > 0 && guard++ < 100)
            {
                var page = WebLogs.ReadChunk(big, true, end);
                Check(page.End == end && page.End > page.Start, "backward progress");
                backTotal += Encoding.UTF8.GetByteCount(page.Text);
                end = page.Start;
            }
            Check(end == 0 && backTotal == size, "backward covers the file exactly");
        }

        // Offsets past the end and an empty file are harmless; control characters never reach the page.
        using (var empty = new MemoryStream())
        {
            var chunk = WebLogs.ReadChunk(empty, true, long.MaxValue);
            Check(chunk.Size == 0 && chunk.Text.Length == 0 && !chunk.HasOlder && !chunk.HasNewer, "empty");
        }
        using (var data = new MemoryStream(Encoding.UTF8.GetBytes("a\0b\u001b[31m\tok\n")))
        {
            var chunk = WebLogs.ReadChunk(data, false, 9_999_999);
            Check(chunk.Text.Length == 0 && chunk.Start == data.Length, "offset past end");
            chunk = WebLogs.ReadChunk(data, false, 0);
            Check(chunk.Text == "a?b?[31m\tok\n", "control characters replaced");
        }
        // A single line longer than a window still makes progress.
        using (var longLine = new MemoryStream(Encoding.ASCII.GetBytes(new string('x', WebLogs.ChunkBytes * 2 + 5) + "\nend\n")))
        {
            var page = WebLogs.ReadChunk(longLine, false, 0);
            Check(page.End == WebLogs.ChunkBytes && page.HasNewer, "long line progresses forward");
        }
    }
}
