using Esc.Panel.Core;
internal sealed class FakeProvisioningStep(string name, List<string> trace, string mode = "ok", bool undoFails = false) : IProvisioningStep
{
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken token)
    {
        trace.Add("apply:" + name);
        if (mode == "clean-fail") throw new NoSideEffectsException("test");
        if (mode == "unknown-fail") throw new InvalidOperationException("test");
        return Task.FromResult<IProvisioningCompensation>(new Undo(name, trace, undoFails));
    }
    private sealed class Undo(string name, List<string> trace, bool fail) : IProvisioningCompensation
    {
        public string Name => name;
        public Task UndoAsync(CancellationToken token) { trace.Add("undo:" + name); if (fail) throw new IOException("test"); return Task.CompletedTask; }
    }
}
