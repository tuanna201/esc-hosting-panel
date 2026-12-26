using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Script.Serialization;
using Esc.Panel.Core;

namespace Esc.ProtectedDirs;

/// <summary>
/// HTTP Basic authentication for chosen sub-folders of one website. Users and PBKDF2 hashes come from a JSON file the ESC
/// Agent writes outside the website folder (%ProgramData%\ESC\ProtectedDirs\{application pool}.json, readable only by that pool).
/// The module decides on the physical path of the request (after 8.3 short names are expanded), so URL tricks such as
/// "PRIVAT~1", trailing dots or alternate data streams cannot reach a protected folder without credentials.
/// If the user file is missing or unreadable the site answers 503 instead of silently serving protected content.
/// </summary>
public sealed class AuthModule : IHttpModule
{
    private static readonly object Gate = new object();
    private static Settings? current;
    private static DateTime lastCheckUtc = DateTime.MinValue;
    private static DateTime loadedWriteUtc = DateTime.MinValue;
    private static bool loadFailed;
    private static readonly byte[] CacheKey = RandomBytes(32);
    private static readonly ConcurrentDictionary<string, DateTime> Accepted = new ConcurrentDictionary<string, DateTime>();
    private static readonly ConcurrentDictionary<string, Failures> Throttle = new ConcurrentDictionary<string, Failures>();
    private const int MaxFailures = 10;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AcceptedLifetime = TimeSpan.FromMinutes(5);
    // Hash of a random password nobody knows: verifying against it makes "unknown user" cost the same as "wrong password".
    private static readonly Lazy<string> DummyHash = new Lazy<string>(() => ProtectedDirectoryHash.Hash(Guid.NewGuid().ToString("N")));

    public void Init(HttpApplication application) => application.PostAuthenticateRequest += OnRequest;
    public void Dispose() { }

    private static void OnRequest(object sender, EventArgs e)
    {
        var context = ((HttpApplication)sender).Context;
        var request = context.Request;
        var settings = Load();
        if (settings is null) { Deny(context, 503, "Protected folders are temporarily unavailable."); return; }
        if (settings.Dirs.Count == 0) return;

        // Alternate data streams and other ':' forms never address a normal file: refuse them outright on a site that has protected folders.
        var rawPath = request.Path ?? "";
        if (rawPath.IndexOf("::", StringComparison.Ordinal) >= 0 || rawPath.IndexOf(':') >= 0) { Deny(context, 404, "Not found."); return; }

        Dir? match = null;
        foreach (var candidate in Candidates(request))
        {
            var found = Match(settings, Canonical(candidate));
            if (found is not null && (match is null || found.FullPath.Length > match.FullPath.Length)) match = found;
        }
        if (match is null) return;

        if (!request.IsSecureConnection && !settings.AllowInsecure)
        {
            var url = "https://" + request.Url.Host + request.RawUrl;
            context.Response.StatusCode = 301;
            context.Response.AddHeader("Location", url);
            context.ApplicationInstance.CompleteRequest();
            return;
        }

        var client = request.UserHostAddress ?? "";
        if (Blocked(client)) { context.Response.AddHeader("Retry-After", "300"); Deny(context, 429, "Too many failed attempts. Try again later."); return; }
        if (Authorized(match, request.Headers["Authorization"], out var presented))
        {
            Throttle.TryRemove(client, out _);
            return;
        }
        if (presented) RecordFailure(client);
        Challenge(context, match.Realm);
    }

    private static IEnumerable<string> Candidates(HttpRequest request)
    {
        string? physical = null, mapped = null;
        try { physical = request.PhysicalPath; } catch (HttpException) { }
        try { mapped = request.MapPath(request.FilePath + request.PathInfo); } catch (HttpException) { }
        if (!string.IsNullOrEmpty(physical)) yield return physical!;
        if (!string.IsNullOrEmpty(mapped)) yield return mapped!;
    }

    // Segment-wise normalisation: Windows ignores trailing dots and spaces in a name, so "private. " is "private".
    internal static string Canonical(string path)
    {
        var full = Path.GetFullPath(path.Replace('/', '\\'));
        var parts = full.Split('\\').Select(p => p.TrimEnd('.', ' ')).ToList();
        var rebuilt = string.Join("\\", parts).TrimEnd('\\');
        if (rebuilt.IndexOf('~') < 0) return rebuilt;
        // Expand 8.3 short names on the part that exists, keep the rest as typed.
        var existing = rebuilt;
        var tail = "";
        while (existing.Length > 3 && !Directory.Exists(existing) && !File.Exists(existing))
        {
            var cut = existing.LastIndexOf('\\');
            if (cut < 0) break;
            tail = existing.Substring(cut) + tail;
            existing = existing.Substring(0, cut);
        }
        var expanded = new StringBuilder(1024);
        var length = GetLongPathName(existing, expanded, expanded.Capacity);
        return (length > 0 && length < expanded.Capacity ? expanded.ToString() : existing) + tail;
    }

    private static Dir? Match(Settings settings, string physical)
    {
        Dir? best = null;
        foreach (var dir in settings.Dirs)
        {
            if (!(physical.Equals(dir.FullPath, StringComparison.OrdinalIgnoreCase) ||
                  physical.StartsWith(dir.FullPath + "\\", StringComparison.OrdinalIgnoreCase))) continue;
            if (best is null || dir.FullPath.Length > best.FullPath.Length) best = dir;
        }
        return best;
    }

    private static bool Authorized(Dir dir, string? header, out bool presented)
    {
        presented = false;
        if (string.IsNullOrEmpty(header) || !header!.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        presented = true;
        string decoded;
        try { decoded = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(header.Substring(6).Trim())); }
        catch (Exception ex) when (ex is FormatException || ex is ArgumentException) { return false; }
        var colon = decoded.IndexOf(':');
        if (colon <= 0 || decoded.Length > 400) return false;
        var name = decoded.Substring(0, colon);
        var password = decoded.Substring(colon + 1);

        var key = Convert.ToBase64String(new HMACSHA256(CacheKey).ComputeHash(Encoding.UTF8.GetBytes(dir.FullPath + "\n" + decoded)));
        if (Accepted.TryGetValue(key, out var until) && until > DateTime.UtcNow) return true;

        var known = dir.Users.TryGetValue(name, out var stored);
        var ok = ProtectedDirectoryHash.Verify(password, known ? stored : DummyHash.Value) && known;
        if (ok)
        {
            if (Accepted.Count > 5000) Accepted.Clear();
            Accepted[key] = DateTime.UtcNow + AcceptedLifetime;
        }
        return ok;
    }

    private static bool Blocked(string client)
    {
        if (!Throttle.TryGetValue(client, out var failures)) return false;
        if (DateTime.UtcNow - failures.Since > FailureWindow) { Throttle.TryRemove(client, out _); return false; }
        return failures.Count >= MaxFailures;
    }

    private static void RecordFailure(string client)
    {
        if (Throttle.Count > 10000) Throttle.Clear();
        Throttle.AddOrUpdate(client, _ => new Failures(1, DateTime.UtcNow),
            (_, old) => DateTime.UtcNow - old.Since > FailureWindow ? new Failures(1, DateTime.UtcNow) : new Failures(old.Count + 1, old.Since));
    }

    private static void Challenge(HttpContext context, string realm)
    {
        context.Response.AddHeader("WWW-Authenticate", "Basic realm=\"" + realm + "\", charset=\"UTF-8\"");
        Deny(context, 401, "Authentication required.");
    }

    private static void Deny(HttpContext context, int status, string message)
    {
        context.Response.TrySkipIisCustomErrors = true;
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain";
        context.Response.Write(message);
        context.ApplicationInstance.CompleteRequest();
    }

    private static Settings? Load()
    {
        var now = DateTime.UtcNow;
        if ((now - lastCheckUtc).TotalSeconds < 2) return loadFailed ? null : current;
        lock (Gate)
        {
            if ((DateTime.UtcNow - lastCheckUtc).TotalSeconds < 2) return loadFailed ? null : current;
            lastCheckUtc = DateTime.UtcNow;
            try
            {
                var file = StateFile();
                var written = File.GetLastWriteTimeUtc(file);
                if (current is not null && written == loadedWriteUtc) { loadFailed = false; return current; }
                var parsed = Parse(File.ReadAllText(file, Encoding.UTF8));
                current = parsed;
                loadedWriteUtc = written;
                loadFailed = false;
                Accepted.Clear(); // a changed file may mean a changed password
                return parsed;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException || ex is FormatException || ex is InvalidCastException || ex is KeyNotFoundException)
            {
                loadFailed = true;
                return null;
            }
        }
    }

    // Same convention as the Agent (ProtectedDirectoriesAction.StateFile).
    internal static string StateFile()
    {
        var root = Environment.GetEnvironmentVariable("ProgramData");
        if (string.IsNullOrEmpty(root)) root = @"C:\ProgramData";
        var pool = Environment.GetEnvironmentVariable("APP_POOL_ID") ?? "";
        if (pool.Length == 0 || pool.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidOperationException("No application pool name.");
        return Path.Combine(root, "ESC", "ProtectedDirs", pool + ".json");
    }

    internal static Settings Parse(string json)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        var root = (Dictionary<string, object>)serializer.DeserializeObject(json);
        if (Convert.ToInt32(root["version"]) != 1) throw new InvalidOperationException("Unsupported file version.");
        var docRoot = Path.GetFullPath((string)root["docRoot"]).TrimEnd('\\');
        var settings = new Settings(root.ContainsKey("allowInsecure") && (bool)root["allowInsecure"]);
        foreach (var item in (object[])root["dirs"])
        {
            var entry = (Dictionary<string, object>)item;
            var relative = ((string)entry["path"]).Replace('/', '\\').Trim('\\');
            if (relative.Length == 0 || relative.Split('\\').Any(p => p == ".." || p == "." || p.Length == 0)) throw new InvalidOperationException("Bad folder path.");
            var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in (object[])entry["users"])
            {
                var user = (Dictionary<string, object>)u;
                var hash = (string)user["hash"];
                if (!ProtectedDirectoryHash.IsWellFormed(hash)) throw new InvalidOperationException("Bad password hash.");
                users[(string)user["name"]] = hash;
            }
            settings.Dirs.Add(new Dir(Path.Combine(docRoot, relative), (string)entry["realm"], users));
        }
        return settings;
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
        return bytes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string shortPath, StringBuilder longPath, int bufferLength);

    internal sealed class Settings
    {
        public Settings(bool allowInsecure) { AllowInsecure = allowInsecure; }
        public bool AllowInsecure { get; }
        public List<Dir> Dirs { get; } = new List<Dir>();
    }
    internal sealed class Dir
    {
        public Dir(string fullPath, string realm, Dictionary<string, string> users) { FullPath = fullPath; Realm = realm; Users = users; }
        public string FullPath { get; }
        public string Realm { get; }
        public Dictionary<string, string> Users { get; }
    }
    private sealed class Failures
    {
        public Failures(int count, DateTime since) { Count = count; Since = since; }
        public int Count { get; }
        public DateTime Since { get; }
    }
}
