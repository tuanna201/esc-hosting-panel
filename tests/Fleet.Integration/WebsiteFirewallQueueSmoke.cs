using Esc.Panel.Data;

internal static class WebsiteFirewallQueueSmoke
{
    internal static async Task RunAsync(string db, Guid admin, Guid adminSession, Guid customer, Guid customerSession,
        AgentIdentity owner, AgentIdentity other)
    {
        var firewall = new MariaDbWebsiteFirewallStore(db);
        var rule = Guid.NewGuid();
        const string local = "198.51.100.12";
        const string remote = "192.0.2.18/28";

        Task<AccountStateResult> Queue(string action, string? allowed = local) =>
            firewall.QueueAsync(admin, adminSession, owner.ServerId, rule, local, remote, action, allowed, default);

        Check(await firewall.ListAsync(customer, customerSession, owner.ServerId, default) is null, "Customer saw firewall rules.");
        Check(await firewall.QueueAsync(customer, customerSession, owner.ServerId, rule, local, remote, "enable", local, default)
            == AccountStateResult.Forbidden, "Customer queued a firewall rule.");
        Check(await Queue("enable", "198.51.100.13") == AccountStateResult.Conflict, "Unexpected website address accepted.");
        Check(await Queue("enable") == AccountStateResult.Success, "Firewall rule could not be queued.");
        Check(await Queue("enable") == AccountStateResult.Success, "Duplicate desired state was rejected.");
        Check(await firewall.ClaimAsync(other, default) is null, "Wrong server claimed the rule.");
        var claims = await Task.WhenAll(firewall.ClaimAsync(owner, default), firewall.ClaimAsync(owner, default));
        var leased = claims.Single(x => x is not null)!;
        Check(leased.RuleId == rule && leased.RemoteAddress == "192.0.2.16/28", "Wrong lease or CIDR normalization.");
        Check(await Queue("remove") == AccountStateResult.Conflict, "Rule was changed with an outstanding lease.");
        Check(!await firewall.CompleteAsync(other, rule, leased.OperationId, leased.LeaseToken, true, default),
            "Wrong server completed the rule.");
        Check(!await firewall.CompleteAsync(owner, rule, leased.OperationId, Guid.NewGuid(), true, default),
            "Wrong lease token accepted.");

        await using (var conn = MariaDbConnections.Create(db))
        {
            await conn.OpenAsync();
            await using var expire = conn.CreateCommand();
            expire.CommandText = "UPDATE website_firewall_rules SET lease_until_utc=DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 1 SECOND) WHERE rule_id=@rule";
            expire.Parameters.AddWithValue("@rule", rule.ToString("D"));
            await expire.ExecuteNonQueryAsync();
        }

        Check(!await firewall.CompleteAsync(owner, rule, leased.OperationId, leased.LeaseToken, true, default),
            "Expired lease completed a firewall rule.");
        Check(await firewall.ClaimAsync(owner, default) is null, "Expired firewall action was replayed automatically.");
        Check(await Queue("remove") == AccountStateResult.Conflict, "An uncertain lease allowed an opposite action.");
        Check(await Queue("enable") == AccountStateResult.Success, "Explicit retry of the same action failed.");
        var retried = await firewall.ClaimAsync(owner, default) ?? throw new Exception("Retry lease missing.");
        Check(retried.OperationId != leased.OperationId && retried.LeaseToken != leased.LeaseToken, "Retry reused ownership.");
        Check(await firewall.CompleteAsync(owner, rule, retried.OperationId, retried.LeaseToken, true, default),
            "Rule could not be finalized.");
        Check(await firewall.CompleteAsync(owner, rule, retried.OperationId, retried.LeaseToken, true, default),
            "Completion could not be safely acknowledged twice.");
        Check(await Queue("remove", null) == AccountStateResult.Success, "Removal required the original site IP configuration.");
        var removal = await firewall.ClaimAsync(owner, default) ?? throw new Exception("Removal lease missing.");
        Check(removal.Action == "remove", "Removal was not sent to the Agent.");
        Check(await firewall.CompleteAsync(owner, rule, removal.OperationId, removal.LeaseToken, true, default),
            "Removal was not recorded.");
        var rules = await firewall.ListAsync(admin, adminSession, owner.ServerId, default);
        Check(rules?.Count == 0, "Removed firewall rule still appears.");
        Console.WriteLine("PASS firewall admin permissions, server ownership, expiry, idempotence and CIDR");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
