using Esc.Panel.Data;

internal sealed class BrowserMfaTests : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public static void Run()
    {
        var clock = new BrowserMfaTests();
        var store = new BrowserMfa(clock);
        var id = Guid.NewGuid();
        var enrollment = clock.now.UtcDateTime;
        var first = store.Remember(id, 5, enrollment);
        if (!store.Matches(id, first.Value, 5, enrollment) ||
            store.Matches(Guid.NewGuid(), first.Value, 5, enrollment) ||
            store.Matches(id, first.Value, 6, enrollment) ||
            store.Matches(id, first.Value, 5, enrollment.AddSeconds(1)) ||
            store.Matches(id, null, 5, enrollment) ||
            store.Matches(id, new string('z',64), 5, enrollment))
            throw new Exception("Invalid browser proof binding");
        var second = store.Remember(id, 5, enrollment);
        if (store.Matches(id, first.Value, 5, enrollment)) throw new Exception("Old proof still allowed");
        clock.now += TimeSpan.FromMinutes(9);
        if (!store.Matches(id, second.Value, 5, enrollment)) throw new Exception("Premature expiry");
        clock.now += TimeSpan.FromMinutes(1);
        if (store.Matches(id, second.Value, 5, enrollment)) throw new Exception("Sliding expiry");
        var third = store.Remember(id, 5, enrollment);
        store.Forget(id);
        if (store.Matches(id, third.Value, 5, enrollment)) throw new Exception("Failed to forget");
        Console.WriteLine("PASS browser MFA binding, rotation, expiry and revocation");
    }
}
