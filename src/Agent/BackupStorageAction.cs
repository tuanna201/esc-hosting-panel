using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Esc.Panel.Agent;

internal sealed record BackupStorageConfig(
    string Provider,
    string? Endpoint,
    string? Region,
    string? Bucket,
    string Prefix);

internal static class BackupStorageAction
{
    internal static async Task<string> PublishFileAsync(
        BackupStorageConfig config,
        string backupRoot,
        Guid siteId,
        Guid backupId,
        string localPath,
        string fileName,
        CancellationToken token)
    {
        Validate(config);
        if (!File.Exists(localPath) || (File.GetAttributes(localPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Backup source artifact is missing or unsafe.");

        if (config.Provider == "local")
            return Path.GetRelativePath(backupRoot, localPath).Replace('\\', '/');

        var key = ObjectKey(config, siteId, backupId, fileName);
        using var client = CreateS3(config);
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = config.Bucket!,
            Key = key,
            FilePath = localPath
        }, token);
        return key;
    }

    internal static async Task MaterializeFileAsync(
        BackupStorageConfig config,
        string backupRoot,
        Guid siteId,
        Guid backupId,
        string storageKey,
        string destinationPath,
        CancellationToken token)
    {
        Validate(config);
        if (!Path.IsPathFullyQualified(destinationPath))
            throw new InvalidOperationException("Absolute materialization path required.");

        if (config.Provider == "local")
        {
            var source = ResolveLocal(backupRoot, siteId, backupId, storageKey);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024*1024, FileOptions.Asynchronous|FileOptions.SequentialScan);
            await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024*1024, FileOptions.Asynchronous|FileOptions.SequentialScan);
            await input.CopyToAsync(output, 1024*1024, token);
            return;
        }

        var expectedPrefix = ObjectSetPrefix(config, siteId, backupId) + "/";
        if (!storageKey.StartsWith(expectedPrefix, StringComparison.Ordinal) || !ValidObjectKey(storageKey))
            throw new InvalidOperationException("Object key is outside the backup set.");

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var client = CreateS3(config);
        using var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = config.Bucket!, Key = storageKey }, token);
        await using var outputStream = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024*1024, FileOptions.Asynchronous|FileOptions.SequentialScan);
        await response.ResponseStream.CopyToAsync(outputStream, 1024*1024, token);
    }

    internal static async Task MaterializeManifestAsync(
        BackupStorageConfig config,
        string backupRoot,
        Guid siteId,
        Guid backupId,
        string destinationPath,
        CancellationToken token)
    {
        var key = config.Provider == "local"
            ? $"{siteId:N}/{backupId:N}/manifest.json"
            : ObjectKey(config, siteId, backupId, "manifest.json");
        await MaterializeFileAsync(config, backupRoot, siteId, backupId, key, destinationPath, token);
    }

    internal static async Task DeleteSetAsync(
        BackupStorageConfig config,
        string backupRoot,
        Guid siteId,
        Guid backupId,
        CancellationToken token)
    {
        Validate(config);
        if (config.Provider == "local")
        {
            var set = Path.Combine(Path.GetFullPath(backupRoot), siteId.ToString("N"), backupId.ToString("N"));
            var root = Path.GetFullPath(backupRoot);
            if (!set.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe local backup set.");
            if (Directory.Exists(set)) SafeDeleteTree(set);
            return;
        }

        using var client = CreateS3(config);
        var prefix = ObjectSetPrefix(config, siteId, backupId) + "/";
        string? continuation = null;
        do
        {
            var list = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = config.Bucket!,
                Prefix = prefix,
                ContinuationToken = continuation,
                MaxKeys = 1000
            }, token);
            var objects = list.S3Objects ?? new List<Amazon.S3.Model.S3Object>();
            if (objects.Count > 0)
            {
                await client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = config.Bucket!,
                    Objects = objects.Select(x => new KeyVersion { Key = x.Key }).ToList(),
                    Quiet = true
                }, token);
            }
            continuation = list.IsTruncated == true ? list.NextContinuationToken : null;
        } while (!string.IsNullOrEmpty(continuation));
    }

    internal static void DeleteLocalStaging(string backupRoot, Guid siteId, Guid backupId)
    {
        var set = Path.Combine(Path.GetFullPath(backupRoot), siteId.ToString("N"), backupId.ToString("N"));
        if (Directory.Exists(set)) SafeDeleteTree(set);
    }

    internal static string ObjectKey(BackupStorageConfig config, Guid siteId, Guid backupId, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 160 ||
            fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid backup object filename.");
        return ObjectSetPrefix(config, siteId, backupId) + "/" + fileName;
    }

    private static string ObjectSetPrefix(BackupStorageConfig config, Guid siteId, Guid backupId) =>
        config.Prefix.Trim('/') + "/" + siteId.ToString("N") + "/" + backupId.ToString("N");

    private static string ResolveLocal(string backupRoot, Guid siteId, Guid backupId, string storageKey)
    {
        if (!ValidObjectKey(storageKey)) throw new InvalidOperationException("Invalid local storage key.");
        var root = Path.GetFullPath(backupRoot);
        var set = Path.Combine(root, siteId.ToString("N"), backupId.ToString("N"));
        var target = Path.GetFullPath(Path.Combine(root, storageKey.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(set + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Local artifact is outside the backup set.");
        EnsurePathNoReparse(set, Path.GetDirectoryName(target)!);
        if (!File.Exists(target) || (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Local backup artifact missing or unsafe.");
        return target;
    }

    private static AmazonS3Client CreateS3(BackupStorageConfig config)
    {
        var access = Environment.GetEnvironmentVariable("ESC_BACKUP_S3_ACCESS_KEY");
        var secret = Environment.GetEnvironmentVariable("ESC_BACKUP_S3_SECRET_KEY");
        var session = Environment.GetEnvironmentVariable("ESC_BACKUP_S3_SESSION_TOKEN");
        if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("S3 credentials are missing on the Agent.");

        AWSCredentials credentials = string.IsNullOrWhiteSpace(session)
            ? new BasicAWSCredentials(access, secret)
            : new SessionAWSCredentials(access, secret, session);

        var s3Config = new AmazonS3Config { ForcePathStyle = true };
        if (!string.IsNullOrWhiteSpace(config.Endpoint))
        {
            if (!Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var endpoint) ||
                (endpoint.Scheme != Uri.UriSchemeHttps &&
                 !(endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback)))
                throw new InvalidOperationException("S3 endpoint must be HTTPS or loopback HTTP.");
            s3Config.ServiceURL = endpoint.ToString().TrimEnd('/');
            s3Config.AuthenticationRegion = string.IsNullOrWhiteSpace(config.Region) ? "us-east-1" : config.Region;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(config.Region)) throw new InvalidOperationException("S3 region is required.");
            s3Config.RegionEndpoint = RegionEndpoint.GetBySystemName(config.Region);
        }
        return new AmazonS3Client(credentials, s3Config);
    }

    private static void Validate(BackupStorageConfig config)
    {
        if (config.Provider is not ("local" or "s3")) throw new InvalidOperationException("Unsupported backup storage provider.");
        if (string.IsNullOrWhiteSpace(config.Prefix) || config.Prefix.Length > 128 || !ValidObjectKey(config.Prefix.Trim('/')))
            throw new InvalidOperationException("Invalid backup storage prefix.");
        if (config.Provider == "s3")
        {
            if (string.IsNullOrWhiteSpace(config.Bucket) || config.Bucket.Length > 128 ||
                !config.Bucket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new InvalidOperationException("Invalid S3 bucket.");
        }
    }

    private static bool ValidObjectKey(string value) =>
        value is { Length: >= 1 and <= 512 } &&
        !value.Contains("..", StringComparison.Ordinal) &&
        !value.Contains('\\') &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.');

    private static void SafeDeleteTree(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Refusing to delete reparse point.");
        foreach (var child in dir.EnumerateFileSystemInfos())
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Refusing to delete reparse point.");
            if (child is DirectoryInfo d) SafeDeleteTree(d.FullName);
            else child.Delete();
        }
        dir.Delete();
    }

    private static void EnsurePathNoReparse(string root, string target)
    {
        var rootFull = Path.GetFullPath(root);
        var current = new DirectoryInfo(Path.GetFullPath(target));
        while (current is not null && current.FullName.Length >= rootFull.Length)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Reparse point in managed backup path.");
            if (string.Equals(current.FullName, rootFull, StringComparison.OrdinalIgnoreCase)) return;
            current = current.Parent;
        }
        throw new InvalidOperationException("Backup path escaped managed root.");
    }
}
