namespace Esc.Panel.Core;
public enum PanelRole { Admin, Reseller, Customer }
public enum PanelPermission { ServerRead, ServerManage, TenantRead, TenantManage, SiteRead, SiteManage, AuditRead }
public sealed record AccessPrincipal(string SubjectId, PanelRole Role, IReadOnlySet<string> TenantIds);
public static class AccessControl
{
    // Tenant assignments are trusted server-side data, never values supplied by the caller.
    public static bool CanAccess(AccessPrincipal? principal, PanelPermission permission, string? tenantId = null)
    {
        if (principal is null || string.IsNullOrWhiteSpace(principal.SubjectId) || !Enum.IsDefined(principal.Role) || !Enum.IsDefined(permission)) return false;
        if (principal.Role == PanelRole.Admin) return true;
        if (permission is PanelPermission.ServerRead or PanelPermission.ServerManage or PanelPermission.AuditRead) return false;
        if (string.IsNullOrWhiteSpace(tenantId) || principal.TenantIds is null || !principal.TenantIds.Any(id => string.Equals(id, tenantId, StringComparison.Ordinal))) return false;
        return principal.Role switch
        {
            PanelRole.Reseller => permission is PanelPermission.TenantRead or PanelPermission.TenantManage or PanelPermission.SiteRead or PanelPermission.SiteManage,
            PanelRole.Customer => permission is PanelPermission.TenantRead or PanelPermission.SiteRead or PanelPermission.SiteManage,
            _ => false
        };
    }
}
