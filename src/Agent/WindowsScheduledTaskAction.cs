using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Esc.Panel.Agent;

internal static class WindowsScheduledTaskAction
{
    internal sealed record TaskDefinition(Guid TaskId, string Name, string ActionKind, string ActionValue, string ScheduleKind, string ScheduleValue, bool Enabled);

    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_NORMAL_ACCOUNT = 0x0200;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const uint USER_PRIV_USER = 1;
    private const int NERR_Success = 0;
    private const int NERR_UserNotFound = 2221;
    private const int ERROR_USER_EXISTS = 2224;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1008 { public uint usri1008_flags; }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? servername, int level, ref USER_INFO_1 buf, out uint parm_err);
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? servername, string username, int level, out IntPtr bufptr);
    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? servername, string username, int level, ref USER_INFO_1008 buf, out uint parm_err);

    internal static void Apply(Guid siteId, string primaryHostname, int port, string privateRoot, string documentRoot,
        string runtimeKind, string? runtimeVersion, IReadOnlyList<TaskDefinition> tasks)
    {
        if (!AgentExecutionPolicy.Allows("ESC_AGENT_LAB_SCHEDULED_TASKS"))
            throw new InvalidOperationException("Scheduled Task lab gate is disabled.");
        if (siteId == Guid.Empty || port is < 1 or > 65535 || tasks is null || tasks.Count > 100) throw new ArgumentException("Invalid scheduled task plan.");

        var siteName = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), siteName);
        var contentRoot = ResolveDocumentRoot(siteRoot, documentRoot);
        var user = "escT" + siteId.ToString("N")[..12];
        var identityRoot = Path.Combine(Path.GetFullPath(privateRoot), ".esc-identities");
        Directory.CreateDirectory(identityRoot);
        EnsureNoReparse(new DirectoryInfo(identityRoot));
        var secretFile = Path.Combine(identityRoot, siteId.ToString("N") + ".task.dpapi");
        var password = EnsureTaskUser(user, secretFile, siteId);
        ApplyReadAcl(contentRoot, user);

        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Windows Task Scheduler COM service is unavailable."))!;
        service.Connect();
        dynamic root = service.GetFolder("\\");
        dynamic folder;
        try { folder = root.GetFolder("\\ESC Hosting Panel"); }
        catch { folder = root.CreateFolder("ESC Hosting Panel", null); }

        var prefix = "ESC-" + siteId.ToString("N")[..12] + "-";
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            ValidateTask(task);
            var taskName = prefix + task.TaskId.ToString("N")[..12];
            expected.Add(taskName);
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "ESC Hosting Panel: " + task.Name;
            definition.Settings.Enabled = task.Enabled;
            definition.Settings.Hidden = false;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT30M";
            definition.Settings.MultipleInstances = 2; // ignore new

            definition.Principal.UserId = Environment.MachineName + "\\" + user;
            definition.Principal.LogonType = 1; // TASK_LOGON_PASSWORD
            definition.Principal.RunLevel = 0; // LUA

            AddTrigger(definition, task);
            AddAction(definition, task, primaryHostname, port, contentRoot, runtimeKind, runtimeVersion);
            folder.RegisterTaskDefinition(taskName, definition, 6, Environment.MachineName + "\\" + user, password, 1);
        }

        var all = folder.GetTasks(0);
        foreach (dynamic registered in all)
        {
            string name = registered.Name;
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !expected.Contains(name))
                folder.DeleteTask(name, 0);
        }
    }

    internal sealed record TaskState(Guid TaskId, DateTime? LastRunUtc, int? ExitCode, bool Running);

    // "Run now" (tasks flagged RunNow) and the last-run state of every registered task of the website. Only tasks this Agent registered
    // (prefix ESC-<site>-<task>) can be started; nothing is created or changed here.
    internal static IReadOnlyList<TaskState> RunAndRead(Guid siteId, IReadOnlyList<(TaskDefinition Task, bool RunNow)> tasks)
    {
        if (!AgentExecutionPolicy.Allows("ESC_AGENT_LAB_SCHEDULED_TASKS"))
            throw new InvalidOperationException("Scheduled Task lab gate is disabled.");
        if (siteId == Guid.Empty || tasks is null || tasks.Count > 100) throw new ArgumentException("Invalid scheduled task plan.");
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Windows Task Scheduler COM service is unavailable."))!;
        service.Connect();
        dynamic root = service.GetFolder("\\");
        dynamic folder = root.GetFolder("\\ESC Hosting Panel");
        var prefix = "ESC-" + siteId.ToString("N")[..12] + "-";
        var started = new List<(TaskDefinition Task, dynamic Registered)>();
        foreach (var (task, runNow) in tasks)
        {
            ValidateTask(task);
            var name = prefix + task.TaskId.ToString("N")[..12];
            dynamic registered;
            try { registered = folder.GetTask(name); } catch { continue; }
            if (runNow && task.Enabled && (int)registered.State != 4) registered.Run(null);
            started.Add((task, registered));
        }
        // Give a just-started task a moment to finish so a quick job is reported in the same pass.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline && tasks.Any(t => t.RunNow) && started.Any(s => (int)s.Registered.State == 4)) Thread.Sleep(1000);
        var states = new List<TaskState>();
        foreach (var (task, registered) in started)
        {
            var running = (int)registered.State == 4;
            int code = (int)registered.LastTaskResult;
            DateTime last = registered.LastRunTime;
            DateTime? lastUtc = last.Year >= 2000 && code != 267011 ? DateTime.SpecifyKind(last, DateTimeKind.Local).ToUniversalTime() : null;
            states.Add(new(task.TaskId, lastUtc, lastUtc is null || running ? null : code, running));
        }
        return states;
    }

    private static void AddTrigger(dynamic definition, TaskDefinition task)
    {
        var now = DateTime.Now;
        if (task.ScheduleKind == "daily")
        {
            if (!TimeOnly.TryParseExact(task.ScheduleValue, "HH:mm", out var time)) throw new ArgumentException("Invalid daily schedule.");
            dynamic trigger = definition.Triggers.Create(2); // daily
            trigger.StartBoundary = now.Date.Add(time.ToTimeSpan()).ToString("s");
            trigger.DaysInterval = 1;
            trigger.Enabled = task.Enabled;
            return;
        }

        if (task.ScheduleKind == "weekly")
        {
            var parts = task.ScheduleValue.Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var weekday) || weekday is < 0 or > 6 || !TimeOnly.TryParseExact(parts[1], "HH:mm", out var at))
                throw new ArgumentException("Invalid weekly schedule.");
            dynamic weekly = definition.Triggers.Create(3); // weekly
            weekly.StartBoundary = now.Date.Add(at.ToTimeSpan()).ToString("s");
            weekly.WeeksInterval = 1;
            weekly.DaysOfWeek = (short)(1 << weekday); // bit 0 = Sunday
            weekly.Enabled = task.Enabled;
            return;
        }
        if (task.ScheduleKind == "monthly")
        {
            var parts = task.ScheduleValue.Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var dayOfMonth) || dayOfMonth is < 1 or > 28 || !TimeOnly.TryParseExact(parts[1], "HH:mm", out var at))
                throw new ArgumentException("Invalid monthly schedule.");
            dynamic monthly = definition.Triggers.Create(4); // monthly
            monthly.StartBoundary = now.Date.Add(at.ToTimeSpan()).ToString("s");
            monthly.DaysOfMonth = 1 << (dayOfMonth - 1);
            monthly.MonthsOfYear = 0xFFF; // every month
            monthly.Enabled = task.Enabled;
            return;
        }

        int interval;
        if (task.ScheduleKind == "hourly")
        {
            if (!int.TryParse(task.ScheduleValue, out var minute) || minute is < 0 or > 59) throw new ArgumentException("Invalid hourly schedule.");
            interval = 60;
            now = new DateTime(now.Year, now.Month, now.Day, now.Hour, minute, 0);
            if (now <= DateTime.Now) now = now.AddHours(1);
        }
        else
        {
            if (!int.TryParse(task.ScheduleValue, out interval) || interval is < 5 or > 1440) throw new ArgumentException("Invalid interval schedule.");
            now = DateTime.Now.AddMinutes(1);
        }

        dynamic repeated = definition.Triggers.Create(1); // time trigger
        repeated.StartBoundary = now.ToString("s");
        repeated.Enabled = task.Enabled;
        if (interval < 1440)
        {
            repeated.Repetition.Interval = "PT" + interval + "M";
            repeated.Repetition.Duration = "P30D";
            repeated.Repetition.StopAtDurationEnd = false;
        }
    }

    private static void AddAction(dynamic definition, TaskDefinition task, string hostname, int port, string contentRoot, string runtimeKind, string? runtimeVersion)
    {
        dynamic action = definition.Actions.Create(0); // exec
        action.WorkingDirectory = contentRoot;
        if (task.ActionKind == "httpGet")
        {
            var curl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "curl.exe");
            if (!File.Exists(curl)) throw new InvalidOperationException("Windows curl.exe is unavailable.");
            if (!ValidHttpPath(task.ActionValue)) throw new ArgumentException("Invalid HTTP task path.");
            action.Path = curl;
            action.Arguments = "--fail --silent --show-error --max-time 30 --header " + Quote("Host: " + hostname) + " " +
                Quote("http://127.0.0.1:" + port + task.ActionValue);
            return;
        }

        if (task.ActionKind != "phpScript" || runtimeKind != "php" || string.IsNullOrWhiteSpace(runtimeVersion))
            throw new InvalidOperationException("PHP scheduled task requires a PHP website runtime.");
        var script = ResolveRelativeFile(contentRoot, task.ActionValue, ".php");
        var variable = "ESC_IIS_LAB_PHP_" + runtimeVersion.Replace('.', '_') + "_CLI";
        var php = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(php) || !Path.IsPathFullyQualified(php) || !File.Exists(php) ||
            (File.GetAttributes(php) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("PHP CLI runtime is unavailable.");
        action.Path = Path.GetFullPath(php);
        action.Arguments = Quote(script);
    }

    private static string EnsureTaskUser(string user, string secretFile, Guid siteId)
    {
        if (UserExists(user))
        {
            if (!File.Exists(secretFile)) throw new InvalidOperationException("Scheduled-task account collides with an unmanaged Windows user.");
            return LoadPassword(secretFile, siteId);
        }

        var password = CreatePassword();
        var info = new USER_INFO_1
        {
            usri1_name = user,
            usri1_password = password,
            usri1_priv = USER_PRIV_USER,
            usri1_comment = "ESC Hosting Panel scheduled task account",
            usri1_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD
        };
        var result = NetUserAdd(null, 1, ref info, out _);
        if (result is not (NERR_Success or ERROR_USER_EXISTS)) throw new InvalidOperationException("Scheduled-task Windows account creation failed.");
        SavePassword(secretFile, siteId, password);
        SetUserEnabled(user);
        return password;
    }

    private static bool UserExists(string user)
    {
        var result = NetUserGetInfo(null, user, 0, out var ptr);
        if (ptr != IntPtr.Zero) NetApiBufferFree(ptr);
        if (result == NERR_Success) return true;
        if (result == NERR_UserNotFound) return false;
        throw new InvalidOperationException("Unable to inspect scheduled-task Windows account.");
    }

    private static void SetUserEnabled(string user)
    {
        var flags = new USER_INFO_1008 { usri1008_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD };
        if (NetUserSetInfo(null, user, 1008, ref flags, out _) != NERR_Success)
            throw new InvalidOperationException("Unable to enable scheduled-task Windows account.");
    }

    private static void ApplyReadAcl(string contentRoot, string user)
    {
        var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, user).Translate(typeof(SecurityIdentifier));
        var directory = new DirectoryInfo(contentRoot);
        EnsureNoReparse(directory);
        var acl = directory.GetAccessControl();
        var prior = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(x => x.IdentityReference.Value == sid.Value).ToArray();
        foreach (var rule in prior) acl.RemoveAccessRuleSpecific(rule);
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(acl);
    }

    private static void SavePassword(string path, Guid siteId, string password)
    {
        var clear = Encoding.UTF8.GetBytes(password);
        var entropy = SHA256.HashData(siteId.ToByteArray());
        byte[]? protectedBytes = null;
        try
        {
            protectedBytes = ProtectedData.Protect(clear, entropy, DataProtectionScope.LocalMachine);
            File.WriteAllBytes(path, protectedBytes);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.SetOwner(admins);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static string LoadPassword(string path, Guid siteId)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Unsafe task identity secret.");
        var protectedBytes = File.ReadAllBytes(path);
        var entropy = SHA256.HashData(siteId.ToByteArray());
        var clear = ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.LocalMachine);
        try { return new UTF8Encoding(false, true).GetString(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); CryptographicOperations.ZeroMemory(protectedBytes); }
    }

    private static string ResolveDocumentRoot(string siteRoot, string relative)
    {
        var basePath = Path.GetFullPath(siteRoot);
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':'))
            throw new InvalidOperationException("Invalid task document root.");
        var target = relative == "." ? basePath : Path.GetFullPath(relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(basePath, Path.Combine));
        if (!string.Equals(target, basePath, StringComparison.OrdinalIgnoreCase) && !target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Task document root escapes site boundary.");
        EnsureNoReparse(new DirectoryInfo(basePath));
        EnsureNoReparse(new DirectoryInfo(target));
        return target;
    }

    private static string ResolveRelativeFile(string root, string relative, string extension)
    {
        if (!ValidRelativePath(relative) || !relative.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid scheduled script.");
        var target = Path.GetFullPath(relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(Path.GetFullPath(root), Path.Combine));
        if (!target.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target) || (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Scheduled script is unavailable or unsafe.");
        return target;
    }

    private static void ValidateTask(TaskDefinition task)
    {
        if (task.TaskId == Guid.Empty || string.IsNullOrWhiteSpace(task.Name) || task.Name.Length > 96 ||
            task.ActionKind is not ("httpGet" or "phpScript") || task.ScheduleKind is not ("daily" or "hourly" or "interval" or "weekly" or "monthly"))
            throw new ArgumentException("Invalid scheduled task.");
    }

    private static bool ValidRelativePath(string value) => value is { Length: >= 1 and <= 512 } && !Path.IsPathRooted(value) &&
        !value.Contains('\\') && !value.Contains(':') && value.Split('/', StringSplitOptions.RemoveEmptyEntries).All(p => p is not ("." or "..") && p.Length <= 128 && !p.Any(char.IsControl));
    private static bool ValidHttpPath(string value) => value is { Length: >= 1 and <= 512 } && value[0] == '/' &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.');
    private static void EnsureNoReparse(DirectoryInfo directory)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unsafe or missing managed directory.");
    }
    private static string Quote(string value) => "\"" + value.Replace("\"", "") + "\"";
    private static string CreatePassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";
        var bytes = RandomNumberGenerator.GetBytes(40);
        try
        {
            var output = new char[40];
            for (var i = 0; i < output.Length; i++) output[i] = chars[bytes[i] % chars.Length];
            return new string(output);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
