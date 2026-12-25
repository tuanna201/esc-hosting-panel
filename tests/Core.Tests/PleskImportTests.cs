using Esc.Panel.Api;
using Esc.Panel.Core;
using Microsoft.Extensions.Configuration;

/// <summary>Plesk import: planner (mapping, conflicts, idempotence), tolerant parsers and the read-only client guards. Fake fixtures only.</summary>
internal static class PleskImportTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static PleskSnapshot Fixture() => new(
        new[]
        {
            new PleskClientRecord(1, "admin", "Administrator", "a@example.test", null, null, "admin", "0", null),
            new PleskClientRecord(2, "Reseller One", "Reseller One Co", "r1@example.test", "R1", "+84 123", "reseller", "0", 1),
            new PleskClientRecord(3, "cust_a", "Customer A", "a@example.test", null, null, "customer", "0", 2),
            new PleskClientRecord(4, "cust-b", "Customer B", "not-an-email", null, "abc", "customer", "0", 1),
            new PleskClientRecord(5, "!!", "Bad", null, null, null, "customer", "0", 1),
        },
        new[]
        {
            new PleskDomainRecord(10, "a.example.test", 0, 3, "Basic", "0"),
            new PleskDomainRecord(11, "www2.a.example.test", 10, 3, "Basic", "0"),
            new PleskDomainRecord(12, "b.example.test", 0, 4, null, "16"),
            new PleskDomainRecord(13, "r.example.test", 0, 2, "Basic", "0"),
            new PleskDomainRecord(14, "orphan.example.test", 0, 99, "Basic", "0"),
        },
        new[] { "Basic", "Pro" });

    private static PleskExisting Existing(string[]? users = null, string[]? ledger = null) =>
        new(new HashSet<string>(users ?? []), None, None, None, new HashSet<string>(ledger ?? []));

    public static void Run()
    {
        Names(); Planning(); Idempotence(); Conflicts(); Parsers(); Guards().GetAwaiter().GetResult();
        Console.WriteLine("PASS plesk import: mapping, conflicts, idempotence, parsers, read-only client guards");
    }

    private static void Names()
    {
        Check(PleskImportPlanner.Username("Cust_A") == "cust_a", "lowercase");
        Check(PleskImportPlanner.Username("a b") == "a-b", "invalid chars");
        Check(PleskImportPlanner.Username("x") == "x00", "pad short");
        Check(PleskImportPlanner.Username("!!") is null, "nothing usable");
        Check(PleskImportPlanner.Username(new string('a', 100))!.Length == 64, "cap 64");
    }

    private static void Planning()
    {
        var plan = PleskImportPlanner.Plan(Fixture(), Existing(), "plesk.example.test");
        PleskImportItem Get(string kind, string contains) => plan.Items.Single(i => i.Kind == kind && i.PleskRef.EndsWith(contains));
        Check(plan.Items.Single(i => i.Kind == "admin").Action == "skip", "admin never imported");
        var reseller = Get(PleskKinds.Reseller, ":2");
        Check(reseller.Action == "create" && reseller.Username == "reseller-one" && reseller.TenantId is null, "reseller mapped");
        var a = Get(PleskKinds.Customer, ":3");
        Check(a.Action == "create" && a.TenantId == "plesk-cust_a" && a.Email == "a@example.test", "customer mapped with tenant");
        var b = Get(PleskKinds.Customer, ":4");
        Check(b.Action == "create" && b.Email is null && b.Warning is not null && b.Phone is null, "bad contact warns, phone dropped");
        Check(Get(PleskKinds.Customer, ":5").Action == "skip", "unusable login skipped");
        Check(plan.Items.Count(i => i.Kind == PleskKinds.Assignment) == 1, "only reseller-owned customers get an assignment");
        Check(Get(PleskKinds.Subscription, ":10").Action == "create" && Get(PleskKinds.Subscription, ":10").PlanRef!.EndsWith("plesk-basic"), "subscription uses plan");
        Check(Get(PleskKinds.Subscription, ":12").PlanRef!.EndsWith("plesk-unknown-plan") && Get(PleskKinds.Subscription, ":12").SubscriptionStatus == "suspended", "unknown plan fallback, non-zero status suspended");
        Check(Get(PleskKinds.Subscription, ":13").Action == "skip", "reseller-owned subscription skipped");
        Check(Get(PleskKinds.Subscription, ":14").Action == "skip", "unknown owner skipped");
        Check(plan.Summary["domainAlias.deferred"] == 1, "aliases counted as deferred");
        Check(plan.Items.Count(i => i.Kind == PleskKinds.Plan && i.Action == "create") == 3, "plans: Basic, Pro, fallback");
    }

    private static void Idempotence()
    {
        var first = PleskImportPlanner.Plan(Fixture(), Existing(), "h");
        var ledger = first.Items.Where(i => i.Action == "create").Select(i => i.Kind + "|" + i.PleskRef).ToArray();
        var again = PleskImportPlanner.Plan(Fixture(), Existing(ledger: ledger), "h");
        Check(!again.Items.Any(i => i.Action == "create"), "second run creates nothing");
        Check(again.Items.Count(i => i.Action == "already-imported") >= 8, "second run reports already imported");
    }

    private static void Conflicts()
    {
        var plan = PleskImportPlanner.Plan(Fixture(), Existing(users: ["cust_a"]), "h");
        var a = plan.Items.Single(i => i.Kind == PleskKinds.Customer && i.PleskRef.EndsWith(":3"));
        Check(a.Action == "conflict", "existing username is a conflict, not overwritten");
        Check(plan.Items.Single(i => i.Kind == PleskKinds.Subscription && i.PleskRef.EndsWith(":10")).Action == "skip", "its subscription is skipped");
    }

    private static void Parsers()
    {
        var clients = PleskReadClient.ParseClients("[{\"id\":2,\"login\":\"r\",\"type\":\"reseller\",\"owner_id\":1},{\"id\":\"3\",\"login\":\"c\",\"owner_client\":{\"id\":2}},{\"login\":\"noid\"}]");
        Check(clients.Count == 2 && clients[0].OwnerId == 1 && clients[1].Id == 3 && clients[1].OwnerId == 2, "client parser tolerant");
        var domains = PleskReadClient.ParseDomains("[{\"id\":1,\"name\":\"a.test\",\"base_domain_id\":0,\"owner_client\":{\"id\":3},\"plan\":{\"name\":\"Basic\"}},{\"id\":2,\"ascii_name\":\"b.test\",\"plan_name\":\"Pro\"}]");
        Check(domains.Count == 2 && domains[0].PlanName == "Basic" && domains[0].OwnerClientId == 3 && domains[1].PlanName == "Pro" && domains[1].BaseDomainId == 0, "domain parser tolerant");
        Check(PleskReadClient.ParsePlanList("{\"code\":0,\"stdout\":\"Basic\\nPro\\n\"}").SequenceEqual(["Basic", "Pro"]), "plan list parser");
        try { PleskReadClient.ParseClients("{}"); throw new Exception("FAIL non-array accepted"); } catch (PleskImportException) { }
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.Headers.GetValues("X-API-Key").Single() != "secret-key-123") return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
            var body = request.RequestUri.AbsolutePath.EndsWith("clients") ? "[]" : request.RequestUri.AbsolutePath.EndsWith("domains") ? "[]" : "{\"code\":0,\"stdout\":\"\"}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static async Task Guards()
    {
        IConfiguration cfg(params (string, string)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build();
        void Rejects(Action a, string code) { try { a(); } catch (PleskImportException e) when (e.Code == code) { return; } throw new Exception("FAIL expected " + code); }
        Rejects(() => PleskTarget.Parse("evil.test", null, null, cfg(("ESC_PANEL_PLESK_ALLOWED_HOSTS", "plesk.test"))), "host_not_allowed");
        Rejects(() => PleskTarget.Parse("plesk.test", null, null, cfg()), "host_not_allowed");
        Rejects(() => PleskTarget.Parse("plesk.test", 8880, false, cfg(("ESC_PANEL_PLESK_ALLOWED_HOSTS", "plesk.test"))), "http_not_allowed");
        Rejects(() => PleskTarget.Parse("plesk.test/x", null, null, cfg(("ESC_PANEL_PLESK_ALLOWED_HOSTS", "plesk.test"))), "invalid_host");
        var target = PleskTarget.Parse("Plesk.test", null, null, cfg(("ESC_PANEL_PLESK_ALLOWED_HOSTS", "plesk.test")));
        Check(target.Port == 8443 && target.Https, "defaults to https 8443");
        var recorder = new Recorder();
        using (var client = new PleskReadClient(target, "secret-key-123", null, recorder))
            await client.ReadSnapshotAsync(CancellationToken.None);
        Check(recorder.Calls.SequenceEqual(["GET /api/v2/clients", "GET /api/v2/domains", "POST /api/v2/cli/service_plan/call"]), "only the fixed read calls are made");
        using (var bad = new PleskReadClient(target, "wrong", null, new Recorder()))
            try { await bad.TestAsync(CancellationToken.None); throw new Exception("FAIL"); }
            catch (PleskImportException e) { Check(e.Code == "unauthorized" && !e.Message.Contains("wrong"), "unauthorized without echoing the key"); }
        Rejects(() => new PleskReadClient(target, "bad key\n", null, recorder), "invalid_key");
    }
}
