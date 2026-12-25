using System.Text;
using System.Text.RegularExpressions;

namespace Esc.Panel.Core;

// Customer "Nhật ký" (web logs): read-only access to the IIS access logs of one managed website.
// The panel queues the same website file operation as the File Manager, with the kinds below. The Agent resolves the
// site's own log folder itself, so the customer never supplies a directory: only a log file name and a byte range.
public static class WebLogs
{
    public const string ListKind = "logs-list";
    public const string ReadKind = "logs-read";
    public const int ChunkBytes = 128 * 1024;
    public const int MaxFiles = 200;

    private static readonly Regex NamePattern = new(@"^(u_ex|u_in|u_nc|ex|in|nc)[0-9]{6,10}\.log$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex RangePattern = new(@"^(tail|from:[0-9]{1,15}|before:[0-9]{1,15})$", RegexOptions.CultureInvariant);

    public static bool IsLogKind(string? kind) => kind is ListKind or ReadKind;

    public static bool IsValidFileName(string? name) => name is { Length: <= 40 } && NamePattern.IsMatch(name);

    public static bool IsValidRange(string? range) => range is { Length: <= 24 } && RangePattern.IsMatch(range);

    // "tail" = the last chunk, "before:N" = the chunk that ends at byte N (older lines), "from:N" = the chunk that starts at byte N.
    public static bool TryParseRange(string? range, out bool backward, out long offset)
    {
        backward = true; offset = long.MaxValue;
        if (!IsValidRange(range)) return false;
        if (range == "tail") return true;
        offset = long.Parse(range![(range.IndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        backward = range.StartsWith("before:", StringComparison.Ordinal);
        return true;
    }

    public sealed record LogChunk(long Size, long Start, long End, bool HasOlder, bool HasNewer, string Text);

    // Reads at most ChunkBytes of whole lines from a log stream that the web server may still be appending to.
    public static LogChunk ReadChunk(Stream stream, bool backward, long offset)
    {
        var size = stream.Length;
        long start, end;
        if (backward)
        {
            end = Math.Min(Math.Max(offset, 0), size);
            start = Math.Max(0, end - ChunkBytes);
        }
        else
        {
            start = Math.Min(Math.Max(offset, 0), size);
            end = Math.Min(size, start + ChunkBytes);
        }
        var buffer = new byte[end - start];
        stream.Seek(start, SeekOrigin.Begin);
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        var from = 0; var to = read;
        if (backward)
        {
            // The window may begin in the middle of a line: drop that partial line unless it is the start of the file (or the only line).
            if (start > 0)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
                from = newline < 0 ? 0 : newline + 1; // one line longer than the window: show it from its middle rather than stall
            }
        }
        else if (start + read < size)
        {
            // The window may end in the middle of a line: stop after the last complete line when there is one.
            var newline = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
            if (newline >= 0) to = newline + 1;
        }
        var text = Encoding.UTF8.GetString(buffer, from, Math.Max(0, to - from));
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            sb.Append(char.IsControl(c) && c is not ('\n' or '\r' or '\t') ? '?' : c);
        var realStart = start + from; var realEnd = start + to;
        return new(size, realStart, realEnd, realStart > 0, realEnd < size, sb.ToString());
    }
}
