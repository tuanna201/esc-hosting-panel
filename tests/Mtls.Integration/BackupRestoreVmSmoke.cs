using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Esc.Panel.Agent;
using Esc.Panel.Core;
using Esc.Panel.Data;
using Microsoft.Data.SqlClient;

internal static class BackupRestoreVmSmoke
{
    internal static async Task RunAsync(string panelDatabase, HttpClient api, LocalLabAgentClient agent, string session)
    {
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build != 14393)
            throw new InvalidOperationException("Windows Server 2016 backup fixture required.");
        var privateRoot = RequireEmptyDirectory("ESC_IIS_LAB_PRIVATE_ROOT");
        var backupRoot = RequireEmptyDirectory("ESC_AGENT_LAB_BACKUP_ROOT");
        if (string.Equals(privateRoot, backupRoot, StringComparison.OrdinalIgnoreCase) ||
            Path.GetRelativePath(privateRoot, backupRoot).Split(Path.DirectorySeparatorChar)[0] != "..")
            throw new InvalidOperationException("Backup storage must be outside the fixture site root.");

        var sqlOptions = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ESC_SQL_LAB_CONNECTION"))
        {
            InitialCatalog = "master", Pooling = false, Enlist = false
        };
        if (!sqlOptions.IntegratedSecurity || !sqlOptions.DataSource.StartsWith(@"localhost\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Local integrated SQL Server access is required for the backup fixture.");
        await using var sql = new SqlConnection(sqlOptions.ConnectionString);
        await sql.OpenAsync();
        if (Convert.ToInt32(await ScalarAsync(sql, "SELECT IS_SRVROLEMEMBER('sysadmin')")) != 1)
            throw new InvalidOperationException("SQL Server lab administrator required.");

        var queue = new MariaDbJobQueue(panelDatabase);
        var host = $"esc-backup-{Guid.NewGuid():N}.invalid";
        const int port = 49381;
        const string tenant = "tenant-a";
        var site = await queue.EnqueueSiteAsync(new QueueSiteRequest(tenant, "lab-backup", "server-a", "windows",
            "backup-vm-" + Guid.NewGuid().ToString("N"), new SiteRequest("backuplab", host, port)));
        var siteId = site.JobId;
        var pool = IisPoolCreateStep.PoolName(siteId);
        var documentRoot = Path.Combine(privateRoot, pool);
        var markerPath = Path.Combine(documentRoot, "marker.txt");
        var original = Guid.NewGuid().ToString("N");
        var altered = Guid.NewGuid().ToString("N");
        var databaseId = Guid.NewGuid();
        var database = "escd_" + databaseId.ToString("N");
        var login = @"IIS APPPOOL\" + pool;
        var cleanup = new Stack<IProvisioningCompensation>();
        bool loginCreated = false, databaseCreated = false, completed = false;
        Console.WriteLine($"Backup/restore fixture: site {siteId:D}, SQL database {database}");

        try
        {
            foreach (var step in WindowsSitePlan.Create(siteId, privateRoot, host, port))
                cleanup.Push(await step.ApplyAsync(CancellationToken.None));
            await File.WriteAllTextAsync(markerPath, original);
            var markerHash = Hash(markerPath);

            await ExecuteSqlAsync(sql, $"CREATE LOGIN [{login}] FROM WINDOWS");
            loginCreated = true;
            await ExecuteSqlAsync(sql, $"CREATE DATABASE [{database}]");
            databaseCreated = true;
            await ExecuteSqlAsync(sql, $"USE [{database}]; CREATE USER [{login}] FOR LOGIN [{login}]; " +
                "CREATE TABLE dbo.BackupProbe (id int NOT NULL PRIMARY KEY, marker varchar(32) NOT NULL); " +
                "INSERT dbo.BackupProbe(id,marker) VALUES (1,@marker);",
                new SqlParameter("@marker", original));
            sql.ChangeDatabase("master");

            // Build a catalog entry for this disposable, actually-created IIS site and SQL database.
            // Keeping fixture provisioning separate lets this test exercise only the backup and restore queues.
            await using (var maria = MariaDbConnections.Create(panelDatabase))
            {
                await maria.OpenAsync();
                await using var command = maria.CreateCommand();
                command.CommandText = """
                    UPDATE provisioning_jobs SET state='succeeded' WHERE job_id=@site AND state='queued';
                    INSERT INTO hosting_websites(site_id,tenant_id,server_id,site_name,create_job_id,created_utc)
                        VALUES(@site,'tenant-a','server-a','backuplab',@site,UTC_TIMESTAMP(6));
                    INSERT INTO website_hosting_settings(site_id,document_root,updated_utc)
                        VALUES(@site,'.',UTC_TIMESTAMP(6));
                    INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc)
                        VALUES(@db,@site,'server-a','sqlserver',@name,@login,128,'ready',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
                    """;
                command.Parameters.AddWithValue("@site", siteId.ToString("D"));
                command.Parameters.AddWithValue("@db", databaseId.ToString("D"));
                command.Parameters.AddWithValue("@name", database);
                command.Parameters.AddWithValue("@login", login);
                await command.ExecuteNonQueryAsync();
            }

            var url = $"/api/v1/tenants/{tenant}/websites/{siteId:D}/backups";
            using var create = await SendAsync(api, session, HttpMethod.Post, url, new { scope = "full", retentionDays = 1 });
            if (create.StatusCode != HttpStatusCode.Accepted) throw new Exception($"Backup request returned {create.StatusCode}.");
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            var backupId = created.RootElement.GetProperty("backupId").GetGuid();
            var backupResult = await agent.RunBackupOperationOnceAsync(privateRoot);
            var backup = await ReadBackupAsync(api, session, url, backupId);
            if (backupResult != LabAgentResult.Succeeded || backup.State != "ready")
                throw new Exception($"Agent backup {backupId:D} failed: {backupResult}, {backup.State}, {backup.LastErrorCode}.");
            var set = Path.Combine(backupRoot, siteId.ToString("N"), backupId.ToString("N"));
            if (!string.Equals(Hash(Path.Combine(set, "manifest.json")), backup.ManifestSha256, StringComparison.Ordinal))
                throw new Exception("Backup manifest checksum recorded by API does not match the artifact.");
            using var itemsResponse = await SendAsync(api, session, HttpMethod.Get, $"{url}/{backupId:D}/items");
            itemsResponse.EnsureSuccessStatusCode();
            var items = await itemsResponse.Content.ReadFromJsonAsync<BackupItemSummary[]>() ?? [];
            if (items.Length != 2 || items.Any(item => item.State != "succeeded") ||
                !items.Any(item => item.Kind == "files" && item.Sha256 == Hash(Path.Combine(set, "files.zip"))) ||
                !items.Any(item => item.DatabaseId == databaseId && item.Sha256 == Hash(Path.Combine(set, $"db-{databaseId:N}.bak"))))
                throw new Exception("File and database backup checksums disagree with the API.");
            Console.WriteLine($"PASS API and mTLS Agent full backup, manifest and artifact checksums ({backupId:D})");

            await File.WriteAllTextAsync(markerPath, altered);
            await ExecuteSqlAsync(sql, $"UPDATE [{database}].dbo.BackupProbe SET marker=@marker WHERE id=1",
                new SqlParameter("@marker", altered));
            if (Hash(markerPath) == markerHash || (string?)await ScalarAsync(sql, $"SELECT marker FROM [{database}].dbo.BackupProbe WHERE id=1") != altered)
                throw new Exception("Fixture changes were not applied before restore.");
            var restoreUrl = $"{url}/{backupId:D}/restore";
            using (var unconfirmed = await SendAsync(api, session, HttpMethod.Post, restoreUrl, new { confirm = false }))
                if (unconfirmed.StatusCode != HttpStatusCode.BadRequest) throw new Exception("Restore must require confirmation.");
            using var restore = await SendAsync(api, session, HttpMethod.Post, restoreUrl, new { confirm = true });
            if (restore.StatusCode != HttpStatusCode.Accepted) throw new Exception($"Restore request returned {restore.StatusCode}.");
            using var restored = JsonDocument.Parse(await restore.Content.ReadAsStringAsync());
            var operationId = restored.RootElement.GetProperty("operationId").GetGuid();
            var restoreResult = await agent.RunRestoreOperationOnceAsync(privateRoot);
            var after = await ReadBackupAsync(api, session, url, backupId);
            if (restoreResult != LabAgentResult.Succeeded || after.LastOperationKind != "restore" || after.LastOperationState != "succeeded" ||
                Hash(markerPath) != markerHash || (string?)await ScalarAsync(sql, $"SELECT marker FROM [{database}].dbo.BackupProbe WHERE id=1") != original)
                throw new Exception($"Restore {operationId:D} failed: {restoreResult}, {after.LastOperationState}, {after.LastErrorCode}.");
            var appPoolSid = (SecurityIdentifier)new NTAccount("IIS AppPool", pool).Translate(typeof(SecurityIdentifier));
            IisSiteCreateStep.VerifyAcl(new DirectoryInfo(documentRoot), appPoolSid);
            completed = true;
            Console.WriteLine($"PASS confirmed API restore through mTLS Agent, original file, IIS isolation and SQL row recovered ({operationId:D})");
        }
        finally
        {
            if (completed)
            {
                await ExecuteSqlAsync(sql, $"DROP DATABASE [{database}]");
                await ExecuteSqlAsync(sql, $"DROP LOGIN [{login}]");
                File.Delete(markerPath);
                while (cleanup.TryPop(out var step)) await step.UndoAsync(CancellationToken.None);
                Console.WriteLine("PASS backup fixture IIS site, pool, database and login removed; artifacts retained.");
            }
            else
            {
                // Keep any partially applied fixture for inspection, just as the Agent does.
                Console.Error.WriteLine($"Backup fixture retained for inspection: {siteId:D}; SQL database created={databaseCreated}; SQL login created={loginCreated}.");
            }
        }
    }

    private static async Task<BackupSummary> ReadBackupAsync(HttpClient api, string session, string url, Guid id)
    {
        using var response = await SendAsync(api, session, HttpMethod.Get, url);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<BackupSummary[]>() ?? []).Single(item => item.BackupId == id);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient api, string session, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri("http://127.0.0.1:18575"), url));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await api.SendAsync(request);
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteSqlAsync(SqlConnection connection, string text, params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static string RequireEmptyDirectory(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (value is null || !Path.IsPathFullyQualified(value))
            throw new InvalidOperationException($"A dedicated {variable} directory is required.");
        var directory = new DirectoryInfo(value);
        if (!directory.Exists || directory.EnumerateFileSystemInfos().Any())
            throw new InvalidOperationException($"{variable} must be an empty directory.");
        for (var current = directory; current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"{variable} includes a reparse point.");
        return directory.FullName;
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
