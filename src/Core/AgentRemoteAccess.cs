namespace Esc.Panel.Core;

public static class AgentRemoteAccess
{
    // Transport gating supplements (never replaces) mTLS, source IP and per-route identity checks.
    public static bool Allowed(string method,string path,bool execution)
    {
        if(method=="POST"&&path=="/agent/v1/telemetry")return true;
        if(!execution||method is not ("GET" or "POST" or "PUT"))return false;
        if(!path.StartsWith("/agent/v1/",StringComparison.Ordinal)||path.Contains('%')||path.Contains('\\')||path.Contains('?')||path.Any(char.IsControl))return false;
        if(path.Split('/').Skip(1).Any(p=>p is "" or "." or ".."))return false;
        // Remote management does not authorize physical backup-retention cleanup.
        return !path.StartsWith("/agent/v1/backup-retention",StringComparison.Ordinal);
    }
}
