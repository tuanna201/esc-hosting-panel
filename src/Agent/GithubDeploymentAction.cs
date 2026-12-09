using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal sealed record GithubDeploymentResult(bool Success,string? Commit,string? ErrorCode);

internal static class GithubDeploymentAction
{
    internal static async Task<GithubDeploymentResult> ExecuteAsync(
        Guid jobId,Guid siteId,string siteParent,string documentRoot,string owner,string repo,string branch,string? requestedCommit,CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_GITHUB_DEPLOY")!="DISPOSABLE_VM_ONLY"||
           Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY")
            return new(false,null,"github-deploy-disabled");
        if(jobId==Guid.Empty||siteId==Guid.Empty||!ValidRepo(owner)||!ValidRepo(repo)||!ValidBranch(branch)||!ValidCommit(requestedCommit))
            return new(false,null,"invalid-deploy-lease");
        var git=FindGit();
        if(git is null)return new(false,null,"git-unavailable");

        var target=ManagedFileAction.ResolveManagedDocumentRoot(siteId,siteParent,documentRoot);
        var scratch=CreateScratch(jobId);
        var source=Path.Combine(scratch,"source");
        var rollback=Path.Combine(scratch,"rollback");
        Directory.CreateDirectory(rollback);
        try
        {
            var url=$"https://github.com/{owner}/{repo}.git";
            var clone=await RunGitAsync(git,scratch,token,"-c","core.symlinks=false","-c","protocol.file.allow=never","-c","submodule.recurse=false","-c","core.hooksPath=NUL","clone","--depth","1","--no-tags","--single-branch","--branch",branch,url,source);
            if(!clone.Success)return new(false,null,"git-clone-failed");
            if(File.Exists(Path.Combine(source,".gitmodules")))return new(false,null,"git-submodules-denied");
            ValidateTree(source,skipGit:true,100_000,2UL*1024*1024*1024);

            if(requestedCommit is not null)
            {
                var head=await ReadHeadAsync(git,source,token);
                if(!string.Equals(head,requestedCommit,StringComparison.OrdinalIgnoreCase))
                {
                    var fetch=await RunGitAsync(git,scratch,token,"-C",source,"-c","core.symlinks=false","-c","protocol.file.allow=never","fetch","--depth","1","origin",requestedCommit);
                    if(!fetch.Success)return new(false,null,"git-commit-unavailable");
                    var checkout=await RunGitAsync(git,scratch,token,"-C",source,"-c","core.hooksPath=NUL","checkout","--detach",requestedCommit);
                    if(!checkout.Success)return new(false,null,"git-checkout-failed");
                }
            }
            var commit=await ReadHeadAsync(git,source,token);
            if(commit is null)return new(false,null,"git-head-invalid");

            var name=IisPoolCreateStep.PoolName(siteId);
            bool restart;
            using(var manager=new ServerManager())
            {
                var site=manager.Sites[name]??throw new InvalidOperationException("Managed IIS site is missing.");
                var pool=manager.ApplicationPools[name]??throw new InvalidOperationException("Managed IIS pool is missing.");
                if(site.State is not(ObjectState.Started or ObjectState.Stopped)||pool.State is not(ObjectState.Started or ObjectState.Stopped))
                    throw new InvalidOperationException("Managed IIS site is transitioning.");
                restart=site.State==ObjectState.Started&&pool.State==ObjectState.Started;
                if((site.State==ObjectState.Started)!=(pool.State==ObjectState.Started))
                    throw new InvalidOperationException("Managed IIS site and pool states differ.");
                if(restart)Stop(site,pool);
            }

            try
            {
                CopyTree(target,rollback,100_000,5UL*1024*1024*1024);
                ClearDirectory(target);
                CopyTree(source,target,100_000,2UL*1024*1024*1024,skipGit:true);
                ValidateTree(target,skipGit:false,100_000,2UL*1024*1024*1024);
                if(restart)Start(siteId);
                return new(true,commit,null);
            }
            catch
            {
                try
                {
                    ClearDirectory(target);
                    CopyTree(rollback,target,100_000,5UL*1024*1024*1024);
                    if(restart)Start(siteId);
                }
                catch{return new(false,null,"deploy-rollback-failed");}
                return new(false,null,"deploy-copy-failed");
            }
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
        catch{return new(false,null,"github-deploy-failed");}
        finally{try{if(Directory.Exists(scratch))Directory.Delete(scratch,true);}catch{}}
    }

    private static string? FindGit()
    {
        var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach(var candidate in new[]{Path.Combine(programFiles,"Git","cmd","git.exe"),Path.Combine(programFiles,"Git","bin","git.exe")})
        {
            var file=new FileInfo(candidate);
            if(file.Exists&&(file.Attributes&FileAttributes.ReparsePoint)==0)return file.FullName;
        }
        return null;
    }

    private static string CreateScratch(Guid jobId)
    {
        var programData=Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var root=Path.Combine(programData,"ESCPanelAgent","deploy-staging");
        EnsureProtected(root);
        var path=Path.Combine(root,jobId.ToString("N"));
        if(Directory.Exists(path))Directory.Delete(path,true);
        var info=new DirectoryInfo(path);info.Create(ProtectedSecurity());
        return info.FullName;
    }

    private static void EnsureProtected(string path)
    {
        var current=new DirectoryInfo(path);
        if(!current.Exists)current.Create(ProtectedSecurity());
        if((current.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe deploy scratch.");
    }

    private static DirectorySecurity ProtectedSecurity()
    {
        var security=new DirectorySecurity();security.SetAccessRuleProtection(true,false);
        var agent=WindowsIdentity.GetCurrent().User??throw new InvalidOperationException("Agent identity unavailable.");
        foreach(var sid in new[]{agent,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null)})
            security.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        security.SetOwner(agent);return security;
    }

    private static async Task<(bool Success,string Output)> RunGitAsync(string git,string home,CancellationToken token,params string[] args)
    {
        var psi=new ProcessStartInfo(git){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"]="0";psi.Environment["GIT_CONFIG_NOSYSTEM"]="1";psi.Environment["GIT_CONFIG_GLOBAL"]="NUL";psi.Environment["HOME"]=home;
        using var process=Process.Start(psi);if(process is null)return(false,"");
        var output=process.StandardOutput.ReadToEndAsync(token);var error=process.StandardError.ReadToEndAsync(token);
        try{await process.WaitForExitAsync(token);}catch(OperationCanceledException){try{if(!process.HasExited)process.Kill(true);}catch{}throw;}
        var stdout=(await output).Trim();_=await error;
        return(process.ExitCode==0,stdout);
    }

    private static async Task<string?> ReadHeadAsync(string git,string repo,CancellationToken token)
    {
        var result=await RunGitAsync(git,Path.GetDirectoryName(repo)!,token,"-C",repo,"rev-parse","HEAD");
        var value=result.Output.Trim().ToLowerInvariant();
        return result.Success&&value.Length==40&&value.All(char.IsAsciiHexDigit)?value:null;
    }

    private static void ValidateTree(string root,bool skipGit,int maxFiles,ulong maxBytes)
    {
        var pending=new Stack<DirectoryInfo>();pending.Push(new DirectoryInfo(root));var files=0;ulong bytes=0;
        while(pending.Count>0)
        {
            var dir=pending.Pop();if((dir.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point denied.");
            foreach(var entry in dir.EnumerateFileSystemInfos())
            {
                if(skipGit&&dir.FullName==root&&entry.Name==".git")continue;
                if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point denied.");
                if(entry is DirectoryInfo child)pending.Push(child);
                else if(entry is FileInfo file){files++;bytes=checked(bytes+(ulong)Math.Max(0,file.Length));if(files>maxFiles||bytes>maxBytes)throw new InvalidOperationException("Deployment tree exceeds limits.");}
            }
        }
    }

    private static void CopyTree(string source,string destination,int maxFiles,ulong maxBytes,bool skipGit=false)
    {
        ValidateTree(source,skipGit,maxFiles,maxBytes);
        Directory.CreateDirectory(destination);
        var sourceRoot=Path.GetFullPath(source);
        foreach(var dir in Directory.EnumerateDirectories(sourceRoot,"*",SearchOption.AllDirectories))
        {
            var relative=Path.GetRelativePath(sourceRoot,dir);
            if(skipGit&&(relative==".git"||relative.StartsWith(".git"+Path.DirectorySeparatorChar,StringComparison.Ordinal)))continue;
            Directory.CreateDirectory(Path.Combine(destination,relative));
        }
        foreach(var file in Directory.EnumerateFiles(sourceRoot,"*",SearchOption.AllDirectories))
        {
            var relative=Path.GetRelativePath(sourceRoot,file);
            if(skipGit&&(relative==".git"||relative.StartsWith(".git"+Path.DirectorySeparatorChar,StringComparison.Ordinal)))continue;
            var target=Path.Combine(destination,relative);Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(file,target,true);
        }
    }

    private static void ClearDirectory(string root)
    {
        var directory=new DirectoryInfo(root);
        if(!directory.Exists||(directory.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe document root.");
        foreach(var entry in directory.EnumerateFileSystemInfos())
        {
            if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point denied.");
            if(entry is DirectoryInfo dir)dir.Delete(true);else entry.Delete();
        }
    }

    private static void Stop(Site site,ApplicationPool pool)
    {
        if(site.State==ObjectState.Started&&site.Stop()!=ObjectState.Stopped)throw new InvalidOperationException("Website did not stop.");
        if(pool.State==ObjectState.Started&&pool.Stop()!=ObjectState.Stopped)throw new InvalidOperationException("Application pool did not stop.");
    }

    private static void Start(Guid siteId)
    {
        var name=IisPoolCreateStep.PoolName(siteId);
        using var manager=new ServerManager();var site=manager.Sites[name]??throw new InvalidOperationException("Managed IIS site is missing.");var pool=manager.ApplicationPools[name]??throw new InvalidOperationException("Managed IIS pool is missing.");
        if(pool.State!=ObjectState.Stopped||site.State!=ObjectState.Stopped)throw new InvalidOperationException("Managed IIS site is not stopped.");
        if(pool.Start()!=ObjectState.Started)throw new InvalidOperationException("Application pool did not start.");
        try{if(site.Start()!=ObjectState.Started)throw new InvalidOperationException("Website did not start.");}catch{try{if(pool.State==ObjectState.Started)pool.Stop();}catch{}throw;}
    }

    private static bool ValidRepo(string? value)=>value is {Length:>=1 and <=100}&&value!="."&&value!=".."&&!value.StartsWith('-')&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidBranch(string? value)=>value is {Length:>=1 and <=100}&&!value.StartsWith('-')&&!value.EndsWith('.')&&!value.EndsWith('/')&&!value.Contains("..",StringComparison.Ordinal)&&!value.Contains("@{",StringComparison.Ordinal)&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.' or '/');
    private static bool ValidCommit(string? value)=>value is null||(value.Length==40&&value.All(char.IsAsciiHexDigit));
}
