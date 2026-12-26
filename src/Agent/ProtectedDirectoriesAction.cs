using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

/// <summary>
/// Password-protected directories, option B: the Agent writes the website's users and PBKDF2 hashes to a private file
/// (%ProgramData%\ESC\ProtectedDirs\{pool}.json, readable only by SYSTEM, Administrators and that pool's identity) and registers the
/// ESC IIS module (Esc.ProtectedDirs, installed in the GAC) for that one website. No Windows accounts are created and the customer's
/// web.config is never touched; only the website's own section in applicationHost.config changes.
/// Order matters for safety: the user file is written before the module is registered, and the module is unregistered before the file
/// is removed, so a protected directory is never served without the module being in front of it.
/// Disabled unless ESC_AGENT_PROTECTED_DIRS=1; the module needs a .NET Framework 4 pool, so ASP.NET Core sites are refused.
/// </summary>
internal static class ProtectedDirectoriesAction
{
    internal sealed record User(string LoginName, string PasswordHash);
    internal sealed record Dir(Guid DirId, string Path, string Realm, IReadOnlyList<User> Users);

    internal const string ModuleName = "EscProtectedDirs";
    internal const string AssemblyFileName = "Esc.ProtectedDirs.dll";
    internal const string PublicKeyToken = "930d0d4fcb8b1510";
    internal const string ModuleType = "Esc.ProtectedDirs.AuthModule, Esc.ProtectedDirs, Version=1.0.0.0, Culture=neutral, PublicKeyToken=" + PublicKeyToken;

    // Same convention as AuthModule.StateFile in the IIS module.
    internal static string StateDirectory => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ESC", "ProtectedDirs");
    internal static string StateFile(string poolName) => System.IO.Path.Combine(StateDirectory, ProtectedDirectoryPolicy.StateFileName(poolName));
    internal static bool IsActive(string poolName) => File.Exists(StateFile(poolName));

    internal static void Apply(Guid siteId, string privateRoot, string documentRoot, string runtimeKind, IReadOnlyList<Dir> dirs)
    {
        if (!AgentExecutionPolicy.Allows("ESC_IIS_LAB_CONFIRM"))
            throw new InvalidOperationException("Disposable VM acknowledgement required.");
        if (Environment.GetEnvironmentVariable("ESC_AGENT_PROTECTED_DIRS") != "1")
            throw new InvalidOperationException("Protected directories are not enabled on this Agent.");
        if (siteId == Guid.Empty || dirs is null) throw new ArgumentException("Invalid protected directories.");
        Validate(dirs);

        var siteName = IisPoolCreateStep.PoolName(siteId);
        var contentRoot = IisWebRulesAction.ResolveManagedRoot(siteId, privateRoot, documentRoot);
        if (dirs.Count > 0 && runtimeKind == "aspnetcore")
            throw new InvalidOperationException("Protected directories need a .NET Framework 4 application pool; ASP.NET Core sites are not supported.");

        if (dirs.Count == 0)
        {
            Unregister(siteName, contentRoot);
            DeleteState(siteName);
            return;
        }

        foreach (var dir in dirs) ConfinedTarget(contentRoot, dir.Path);
        EnsureModuleInstalled();
        WriteState(siteName, contentRoot, dirs);
        Register(siteName, contentRoot);
        Verify(siteName, contentRoot, dirs);
    }

    /// <summary>Called when a website is removed: unregisters the module and deletes the user file so no hashes are left behind.</summary>
    internal static void Cleanup(Guid siteId, string privateRoot, string documentRoot)
    {
        var siteName = IisPoolCreateStep.PoolName(siteId);
        if (!IsActive(siteName)) return;
        Unregister(siteName, IisWebRulesAction.ResolveManagedRoot(siteId, privateRoot, documentRoot));
        DeleteState(siteName);
    }

    internal static void Validate(IReadOnlyList<Dir> dirs)
    {
        if (dirs.Count > ProtectedDirectoryPolicy.MaxDirsPerSite) throw new ArgumentException("Too many protected directories.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            if (!ProtectedDirectoryPolicy.TryNormalizeDir(dir.Path, out var normal) || normal != dir.Path || !paths.Add(dir.Path))
                throw new ArgumentException("Invalid protected directory path.");
            if (!ProtectedDirectoryPolicy.ValidRealm(dir.Realm)) throw new ArgumentException("Invalid realm.");
            if (dir.Users.Count > ProtectedDirectoryPolicy.MaxUsersPerDir) throw new ArgumentException("Too many users.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var user in dir.Users)
                if (!ProtectedDirectoryPolicy.ValidLogin(user.LoginName) || !names.Add(user.LoginName) || !ProtectedDirectoryHash.IsWellFormed(user.PasswordHash))
                    throw new ArgumentException("Invalid protected directory user.");
        }
    }

    private static string ConfinedTarget(string contentRoot, string relative)
    {
        var target = FtpAccountPolicy.ResolveUnder(contentRoot, relative);
        // Walk the existing part of the path: a junction or symlink would let the protected name point somewhere unexpected.
        for (var current = new DirectoryInfo(Directory.Exists(target) ? target : System.IO.Path.GetDirectoryName(target)!);
             current is not null && current.FullName.Length >= contentRoot.Length; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Reparse point in a protected directory path.");
        return target;
    }

    private static void WriteState(string siteName, string contentRoot, IReadOnlyList<Dir> dirs)
    {
        var document = new
        {
            version = 1,
            docRoot = contentRoot,
            allowInsecure = Environment.GetEnvironmentVariable("ESC_AGENT_PROTECTED_DIRS_ALLOW_HTTP") == "1", // lab only: lets a throwaway HTTP site be tested
            dirs = dirs.Select(d => new
            {
                path = d.Path,
                realm = d.Realm,
                users = d.Users.Select(u => new { name = u.LoginName, hash = u.PasswordHash }).ToArray()
            }).ToArray()
        };
        var json = JsonSerializer.Serialize(document);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var pool = (SecurityIdentifier)new NTAccount("IIS APPPOOL\\" + siteName).Translate(typeof(SecurityIdentifier));

        if (!Directory.Exists(StateDirectory))
        {
            var folder = new DirectorySecurity();
            folder.SetAccessRuleProtection(true, false);
            folder.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.CreateDirectory(StateDirectory);
        }

        var finalPath = StateFile(siteName);
        var temp = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(admins);
            acl.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(pool, FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(temp).SetAccessControl(acl);
            File.Move(temp, finalPath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void DeleteState(string siteName)
    {
        var path = StateFile(siteName);
        if (File.Exists(path)) File.Delete(path);
    }

    private static void Register(string siteName, string contentRoot)
    {
        using var manager = new ServerManager();
        var site = manager.Sites[siteName] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        var pool = manager.ApplicationPools[siteName] ?? throw new InvalidOperationException("Managed pool is missing.");
        var app = site.Applications["/"] ?? throw new InvalidOperationException("Root application is missing.");
        var vdir = app.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory is missing.");
        if (!string.Equals(app.ApplicationPoolName, siteName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(System.IO.Path.GetFullPath(vdir.PhysicalPath), contentRoot, StringComparison.OrdinalIgnoreCase) ||
            pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity)
            throw new InvalidOperationException("Managed site ownership differs.");
        // A managed module needs the .NET Framework 4 integrated pipeline; switching the runtime recycles only this site's pool.
        pool.ManagedPipelineMode = ManagedPipelineMode.Integrated;
        pool.ManagedRuntimeVersion = "v4.0";
        var collection = manager.GetApplicationHostConfiguration().GetSection("system.webServer/modules", siteName).GetCollection();
        RemoveModule(collection);
        var item = collection.CreateElement("add");
        item["name"] = ModuleName;
        item["type"] = ModuleType;
        collection.Add(item);
        manager.CommitChanges();
    }

    private static void Unregister(string siteName, string contentRoot)
    {
        using var manager = new ServerManager();
        if (manager.Sites[siteName] is null) return; // site already gone: nothing is registered for it any more
        var collection = manager.GetApplicationHostConfiguration().GetSection("system.webServer/modules", siteName).GetCollection();
        RemoveModule(collection);
        manager.CommitChanges();
        using var verify = new ServerManager();
        if (Registered(verify, siteName)) throw new InvalidOperationException("Module unregistration verification failed.");
    }

    private static void RemoveModule(ConfigurationElementCollection collection)
    {
        for (var i = collection.Count - 1; i >= 0; i--)
            if (string.Equals(collection[i]["name"] as string, ModuleName, StringComparison.Ordinal)) collection.RemoveAt(i);
    }

    private static bool Registered(ServerManager manager, string siteName) =>
        manager.GetApplicationHostConfiguration().GetSection("system.webServer/modules", siteName).GetCollection().Cast<ConfigurationElement>()
            .Any(e => string.Equals(e["name"] as string, ModuleName, StringComparison.Ordinal) && string.Equals(e["type"] as string, ModuleType, StringComparison.Ordinal));

    private static void Verify(string siteName, string contentRoot, IReadOnlyList<Dir> dirs)
    {
        using var verify = new ServerManager();
        var pool = verify.ApplicationPools[siteName];
        if (!Registered(verify, siteName) || pool is null || pool.ManagedRuntimeVersion != "v4.0" || pool.ManagedPipelineMode != ManagedPipelineMode.Integrated)
            throw new InvalidOperationException("Protected directory registration verification failed.");
        using var document = JsonDocument.Parse(File.ReadAllText(StateFile(siteName)));
        if (document.RootElement.GetProperty("dirs").GetArrayLength() != dirs.Count)
            throw new InvalidOperationException("Protected directory file verification failed.");
    }

    // The module lives in the GAC so any .NET Framework 4 pool can load it by its strong name. Installed once, only when absent or different.
    private static void EnsureModuleInstalled()
    {
        var bundled = System.IO.Path.Combine(AppContext.BaseDirectory, AssemblyFileName);
        if (!File.Exists(bundled)) throw new InvalidOperationException("The ESC IIS module is not part of this Agent installation.");
        var installed = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "assembly", "GAC_MSIL",
            "Esc.ProtectedDirs", "v4.0_1.0.0.0__" + PublicKeyToken, AssemblyFileName);
        if (File.Exists(installed) && Sha256(installed) == Sha256(bundled)) return;

        var powershell = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
            "$ErrorActionPreference='Stop'; [void][System.Reflection.Assembly]::Load('System.EnterpriseServices, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a'); (New-Object System.EnterpriseServices.Internal.Publish).GacInstall($env:ESC_GAC_DLL)" })
            start.ArgumentList.Add(argument);
        start.Environment["ESC_GAC_DLL"] = bundled;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        if (!process.WaitForExit(60_000)) { try { process.Kill(); } catch (InvalidOperationException) { } throw new InvalidOperationException("GAC installation timed out."); }
        if (process.ExitCode != 0 || !File.Exists(installed)) throw new InvalidOperationException("GAC installation of the ESC IIS module failed.");
        if (Sha256(installed) != Sha256(bundled)) throw new InvalidOperationException("A different version of the ESC IIS module is already in the GAC; raise the module version.");
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
