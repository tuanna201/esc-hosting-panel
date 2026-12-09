using Esc.Panel.Core;
internal sealed class FakeJournal(List<string> trace, string? failAt = null) : IProvisioningJournal
{
    public Task RecordAsync(string step, string state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entry = $"journal:{step}:{state}";
        trace.Add(entry);
        if (state == failAt) throw new IOException("Simulated journal failure");
        return Task.CompletedTask;
    }
}
