using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Esc.Panel.Core;

public sealed record FileContentEvidence(string Path,long Size,string Sha256);
public static class FileManifestComparison
{
    // Backup paths are relative to Document Root; retained evidence is relative to Site Root.
    public static string Compare(IReadOnlyList<FileContentEvidence> retained,IReadOnlyList<FileContentEvidence> backup,string documentRoot)
    {
        ArgumentNullException.ThrowIfNull(retained);ArgumentNullException.ThrowIfNull(backup);
        if(documentRoot!="."&&!ValidPath(documentRoot))throw new ArgumentException("Invalid document root.");
        var all=Normalize(retained);
        var expected=Normalize(backup);
        var prefix=documentRoot=="."?"":documentRoot.TrimEnd('/')+"/";
        var actual=new Dictionary<string,FileContentEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in all.Values)
            if(file.Path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                actual.Add(file.Path[prefix.Length..],file);
        if(actual.Count!=expected.Count)throw new InvalidOperationException("Retained and backup file counts differ.");
        foreach(var (path,file) in expected)
            if(!actual.TryGetValue(path,out var current)||file.Size!=current.Size||!string.Equals(file.Sha256,current.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Retained file does not match verified backup.");
        var canonical=string.Join("\n",expected.Values.OrderBy(f=>f.Path,StringComparer.Ordinal).Select(f=>f.Path+"\t"+f.Size.ToString(CultureInfo.InvariantCulture)+"\t"+f.Sha256.ToUpperInvariant()))+"\n";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
    private static Dictionary<string,FileContentEvidence> Normalize(IReadOnlyList<FileContentEvidence> files)
    {
        if(files.Count>100000)throw new ArgumentException("Too many manifest entries.");
        var result=new Dictionary<string,FileContentEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in files)
            if(file is null||!ValidPath(file.Path)||file.Size<0||file.Sha256 is not {Length:64}||!file.Sha256.All(char.IsAsciiHexDigit)||!result.TryAdd(file.Path,file))
                throw new ArgumentException("Invalid or colliding manifest entry.");
        return result;
    }
    private static bool ValidPath(string? path)=>path is {Length:>0 and <=1024}&&!path.Contains('\\')&&!path.Contains(':')&&!path.Any(char.IsControl)&&!path.Split('/').Any(p=>p is "" or "." or "..");
}
