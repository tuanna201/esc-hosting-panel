namespace Esc.Panel.Core;
public enum ProvisioningOutcome { Completed, RolledBack, VerifiedAndRemoved, NeedsAttention }
public sealed record ProvisioningResult(ProvisioningOutcome Outcome, IReadOnlyList<string> FailedCompensations, string? FailedStep = null);
public sealed class NoSideEffectsException(string message) : Exception(message);
public interface IProvisioningCompensation { string Name { get; } Task UndoAsync(CancellationToken cancellationToken); }
public interface IProvisioningStep { Task<IProvisioningCompensation> ApplyAsync(CancellationToken cancellationToken); }
public interface IProvisioningJournal { Task RecordAsync(string step, string state, CancellationToken cancellationToken); }
public static class ProvisioningWorkflow
{
    public static Task<ProvisioningResult> ExecuteAsync(IReadOnlyList<IProvisioningStep> steps, CancellationToken cancellationToken = default) => RunAsync(steps, false, cancellationToken);
    public static Task<ProvisioningResult> VerifyAndRemoveAsync(IReadOnlyList<IProvisioningStep> steps, CancellationToken cancellationToken = default) => RunAsync(steps, true, cancellationToken);
    public static Task<ProvisioningResult> ExecuteJournaledAsync(IReadOnlyList<IProvisioningStep> steps, IProvisioningJournal journal, CancellationToken cancellationToken = default) => RunAsync(steps, false, cancellationToken, journal ?? throw new ArgumentNullException(nameof(journal)));
    private static async Task<ProvisioningResult> RunAsync(IReadOnlyList<IProvisioningStep> steps, bool removeOnSuccess, CancellationToken cancellationToken, IProvisioningJournal? journal = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var completed = new Stack<IProvisioningCompensation>();
        string? failedStep = null;
        var applying = false;
        try
        {
            foreach (var step in steps)
            {
                failedStep = step.GetType().Name;
                cancellationToken.ThrowIfCancellationRequested();
                if (journal is not null) await journal.RecordAsync(failedStep, "starting", cancellationToken);
                applying = true;
                var undo = await step.ApplyAsync(cancellationToken);
                if (undo is null) throw new InvalidOperationException("Step did not return compensation.");
                completed.Push(undo);
                applying = false;
                if (journal is not null) await journal.RecordAsync(failedStep, "applied", cancellationToken);
            }
            if (journal is not null) await journal.RecordAsync("workflow", "completed", cancellationToken);
            if (!removeOnSuccess) return new(ProvisioningOutcome.Completed, Array.Empty<string>());
            var cleanup = await RollbackAsync(completed, journal);
            return new(cleanup.Count == 0 ? ProvisioningOutcome.VerifiedAndRemoved : ProvisioningOutcome.NeedsAttention, cleanup);
        }
        catch (Exception failure)
        {
            // A step may have committed a resource before failing to verify it. Preserve
            // its dependencies until an operator reconciles the unknown state.
            var uncertain = (journal is not null || removeOnSuccess) && applying && failure is not NoSideEffectsException;
            var failures = uncertain ? new List<string> { "unknown-step-state" } : await RollbackAsync(completed, journal);
            if (journal is not null)
            {
                try {
                    await journal.RecordAsync("failure", failure.GetType().Name + "-" + unchecked((uint)failure.HResult).ToString("X8"), CancellationToken.None);
                    await journal.RecordAsync("workflow", "failed", CancellationToken.None);
                }
                catch { if (!failures.Contains("journal")) failures.Add("journal"); }
            }
            return new(failure is NoSideEffectsException && failures.Count == 0 ? ProvisioningOutcome.RolledBack : ProvisioningOutcome.NeedsAttention, failures, failedStep);
        }
    }
    private static async Task<List<string>> RollbackAsync(Stack<IProvisioningCompensation> completed, IProvisioningJournal? journal)
    {
        var failures = new List<string>();
        while (completed.TryPop(out var compensation))
        {
            if (journal is not null) { try { await journal.RecordAsync(compensation.Name, "undo-starting", CancellationToken.None); } catch { if (!failures.Contains("journal")) failures.Add("journal"); } }
            try
            {
                await compensation.UndoAsync(CancellationToken.None);
                if (journal is not null) { try { await journal.RecordAsync(compensation.Name, "undone", CancellationToken.None); } catch { if (!failures.Contains("journal")) failures.Add("journal"); } }
            }
            catch { failures.Add(compensation.Name); }
        }
        return failures;
    }
}
