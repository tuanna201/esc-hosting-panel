using System.Text;

namespace Esc.Panel.Core;

// Plesk -> ESC panel import: pure data model and planner (no network, no database). See docs/plesk-migration.md.
public sealed record PleskClientRecord(long Id, string Login, string Name, string? Email, string? Company, string? Phone,
    string Type, string? Status, long? OwnerId);
public sealed record PleskDomainRecord(long Id, string Name, long BaseDomainId, long? OwnerClientId, string? PlanName, string? Status);
public sealed record PleskSnapshot(IReadOnlyList<PleskClientRecord> Clients, IReadOnlyList<PleskDomainRecord> Domains, IReadOnlyList<string> PlanNames);

/// <summary>What the panel already has. Ledger keys are "kind|pleskRef" of items from earlier, not rolled back, import runs.</summary>
public sealed record PleskExisting(
    IReadOnlySet<string> Usernames, IReadOnlySet<string> TenantIds, IReadOnlySet<string> PlanCodes,
    IReadOnlySet<string> SubscriptionServiceIds, IReadOnlySet<string> LedgerKeys);

public static class PleskKinds
{
    public const string Reseller = "reseller", Customer = "customer", Plan = "plan", Subscription = "subscription", Assignment = "assignment";
}

public sealed record PleskImportItem(
    string Kind, string PleskRef, string Name, string Action, string? Reason,
    string? Username = null, string? TenantId = null, string? PlanCode = null, string? ServiceId = null,
    string? ParentRef = null, string? PlanRef = null, string? ContactName = null, string? Email = null,
    string? Company = null, string? Phone = null, string? SubscriptionStatus = null, string? Warning = null);

public sealed record PleskImportPlan(IReadOnlyList<PleskImportItem> Items, IReadOnlyDictionary<string, int> Summary);

public static class PleskImportPlanner
{
    public const string Create = "create", AlreadyImported = "already-imported", Conflict = "conflict", Skip = "skip";

    public static string Ref(string hostKey, string kind, string id) => hostKey + ":" + kind + ":" + id;

    /// <summary>Lowercase panel username from a Plesk login; null when nothing usable is left.</summary>
    public static string? Username(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        var sb = new StringBuilder();
        foreach (var c in login.Trim().ToLowerInvariant())
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-');
        var text = sb.ToString().Trim('-', '.', '_');
        if (text.Length == 0) return null;
        if (text.Length < 3) text = text.PadRight(3, '0');
        return text.Length > 64 ? text[..64] : text;
    }

    public static string? Slug(string? value, int max)
    {
        var u = Username(value);
        if (u is null) return null;
        u = u.Replace('.', '-').Replace('_', '-');
        return u.Length > max ? u[..max] : u;
    }

    public static string HostKey(string host) => new string(host.Trim().ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.').ToArray());

    public static PleskImportPlan Plan(PleskSnapshot snapshot, PleskExisting existing, string hostKey)
    {
        var items = new List<PleskImportItem>();
        var takenUsers = new HashSet<string>(existing.Usernames, StringComparer.Ordinal);
        var takenTenants = new HashSet<string>(existing.TenantIds, StringComparer.Ordinal);
        var takenPlans = new HashSet<string>(existing.PlanCodes, StringComparer.Ordinal);
        var takenServices = new HashSet<string>(existing.SubscriptionServiceIds, StringComparer.Ordinal);
        var resellerIds = new HashSet<long>();
        var importedCustomers = new Dictionary<long, string>(); // plesk id -> customer ref (will exist after the run)
        var planRefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // plesk plan name -> plan ref

        foreach (var c in snapshot.Clients.OrderBy(c => c.Id))
        {
            var type = (c.Type ?? "").ToLowerInvariant();
            if (type == "admin") { items.Add(new("admin", Ref(hostKey, "client", c.Id.ToString()), c.Login, Skip, "Plesk administrator is never imported")); continue; }
            if (type is not ("reseller" or "customer")) { items.Add(new(type, Ref(hostKey, "client", c.Id.ToString()), c.Login, Skip, "Unknown client type")); continue; }
            var kind = type == "reseller" ? PleskKinds.Reseller : PleskKinds.Customer;
            var pleskRef = Ref(hostKey, kind, c.Id.ToString());
            if (kind == PleskKinds.Reseller) resellerIds.Add(c.Id);
            var username = Username(c.Login);
            if (username is null) { items.Add(new(kind, pleskRef, c.Login, Skip, "Login cannot be converted to a panel username")); continue; }
            var tenantId = kind == PleskKinds.Customer ? "plesk-" + username : null;
            if (existing.LedgerKeys.Contains(kind + "|" + pleskRef))
            {
                items.Add(new(kind, pleskRef, c.Login, AlreadyImported, null, username, tenantId));
                if (kind == PleskKinds.Customer) importedCustomers[c.Id] = pleskRef;
                continue;
            }
            if (takenUsers.Contains(username) || (tenantId is not null && takenTenants.Contains(tenantId)))
            {
                items.Add(new(kind, pleskRef, c.Login, Conflict, "Username or tenant already exists in the panel and was not imported from Plesk", username, tenantId));
                continue;
            }
            takenUsers.Add(username);
            if (tenantId is not null) { takenTenants.Add(tenantId); importedCustomers[c.Id] = pleskRef; }
            var name = Clean(c.Name, 200) ?? c.Login;
            var warning = !string.IsNullOrWhiteSpace(c.Email) && ContactProfile.ValidEmail(c.Email.Trim()) ? null : "Missing or invalid e-mail: contact profile not created";
            items.Add(new(kind, pleskRef, c.Login, Create, null, username, tenantId, ContactName: name, Email: warning is null ? c.Email!.Trim() : null,
                Company: Clean(c.Company, 200), Phone: CleanPhone(c.Phone), Warning: warning,
                ParentRef: c.OwnerId is { } owner ? Ref(hostKey, PleskKinds.Reseller, owner.ToString()) : null));
        }

        // Customers owned by a reseller get an assignment record (the reseller is attached to the customer's tenant).
        foreach (var item in items.Where(i => i.Kind == PleskKinds.Customer && i.Action is Create or AlreadyImported).ToList())
        {
            if (item.Action != Create || item.ParentRef is null) continue;
            var ownerId = long.Parse(item.ParentRef[(item.ParentRef.LastIndexOf(':') + 1)..]);
            if (!resellerIds.Contains(ownerId)) continue;
            items.Add(new(PleskKinds.Assignment, item.PleskRef + "<-" + item.ParentRef, item.Username + " <- reseller " + ownerId, Create, null,
                TenantId: item.TenantId, ParentRef: item.ParentRef, PlanRef: item.PleskRef));
        }

        var planNames = snapshot.PlanNames.Concat(snapshot.Domains.Where(d => d.BaseDomainId == 0 && !string.IsNullOrWhiteSpace(d.PlanName)).Select(d => d.PlanName!))
            .Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
        foreach (var plan in planNames)
        {
            var slug = Slug(plan, 56);
            if (slug is null) continue;
            var code = "plesk-" + slug;
            var pleskRef = Ref(hostKey, PleskKinds.Plan, code);
            planRefs[plan] = pleskRef;
            if (existing.LedgerKeys.Contains(PleskKinds.Plan + "|" + pleskRef)) items.Add(new(PleskKinds.Plan, pleskRef, plan, AlreadyImported, null, PlanCode: code));
            else if (takenPlans.Contains(code)) items.Add(new(PleskKinds.Plan, pleskRef, plan, Conflict, "Plan code already exists", PlanCode: code));
            else { takenPlans.Add(code); items.Add(new(PleskKinds.Plan, pleskRef, plan, Create, "Created disabled with placeholder limits; set real limits before enabling", PlanCode: code)); }
        }
        // Subscriptions without a plan name use one shared placeholder plan.
        var needsFallback = snapshot.Domains.Any(d => d.BaseDomainId == 0 && string.IsNullOrWhiteSpace(d.PlanName));
        const string fallbackName = "Plesk (không rõ gói)";
        if (needsFallback)
        {
            var code = "plesk-unknown-plan";
            var pleskRef = Ref(hostKey, PleskKinds.Plan, code);
            planRefs[""] = pleskRef;
            if (existing.LedgerKeys.Contains(PleskKinds.Plan + "|" + pleskRef)) items.Add(new(PleskKinds.Plan, pleskRef, fallbackName, AlreadyImported, null, PlanCode: code));
            else if (takenPlans.Contains(code)) items.Add(new(PleskKinds.Plan, pleskRef, fallbackName, Conflict, "Plan code already exists", PlanCode: code));
            else items.Add(new(PleskKinds.Plan, pleskRef, fallbackName, Create, "Placeholder for subscriptions whose Plesk plan is unknown", PlanCode: code));
        }

        foreach (var d in snapshot.Domains.Where(d => d.BaseDomainId == 0).OrderBy(d => d.Id))
        {
            var pleskRef = Ref(hostKey, PleskKinds.Subscription, d.Id.ToString());
            var serviceId = hostKey + "-d" + d.Id;
            var name = Clean(d.Name, 128) ?? "domain-" + d.Id;
            if (d.OwnerClientId is not { } owner || !importedCustomers.TryGetValue(owner, out var customerRef))
            {
                var reason = d.OwnerClientId is { } o && resellerIds.Contains(o) ? "Reseller-owned subscription (needs a tenant; not in this slice)"
                    : "Owner is not an imported customer";
                items.Add(new(PleskKinds.Subscription, pleskRef, name, Skip, reason, ServiceId: serviceId));
                continue;
            }
            if (existing.LedgerKeys.Contains(PleskKinds.Subscription + "|" + pleskRef) || takenServices.Contains(serviceId))
            { items.Add(new(PleskKinds.Subscription, pleskRef, name, AlreadyImported, null, ServiceId: serviceId, ParentRef: customerRef)); continue; }
            var planKey = string.IsNullOrWhiteSpace(d.PlanName) ? "" : d.PlanName.Trim();
            var status = (d.Status ?? "").ToLowerInvariant() is "" or "0" or "active" or "ok" ? "active" : "suspended";
            items.Add(new(PleskKinds.Subscription, pleskRef, name, Create, null, ServiceId: serviceId, ParentRef: customerRef,
                PlanRef: planRefs.GetValueOrDefault(planKey), SubscriptionStatus: status));
        }

        var summary = items.GroupBy(i => i.Kind + "." + i.Action).ToDictionary(g => g.Key, g => g.Count());
        var aliases = snapshot.Domains.Count(d => d.BaseDomainId != 0);
        if (aliases > 0) summary["domainAlias.deferred"] = aliases;
        return new(items, summary);
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length == 0) return null;
        return text.Length > max ? text[..max] : text;
    }
    private static string? CleanPhone(string? value)
    {
        var text = Clean(value, 40);
        return text is not null && text.All(c => char.IsAsciiDigit(c) || c is ' ' or '+' or '-' or '.' or '(' or ')') ? text : null;
    }
}
