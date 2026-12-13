using Otomo.Core;
using Otomo.Durable;

namespace Otomo.Runtime.Inputs;

/// <summary>
/// Input requests whose asker waits in process instead of a sleeping task (spec 13 §6.4 elicitation, §6.5 agent-identity
/// calls): the request is committed outside a task phase and the caller blocks until the user answers, the timeout
/// expires (the request becomes <c>Expired</c>) or the caller gives up (<c>Cancelled</c>). A server restart ends the wait;
/// answering such an orphaned request is refused (<see cref="InputRequestService"/>).
/// </summary>
public sealed class InProcessInputs(DurableHarness harness, InputWaiters waiters, TimeProvider time)
{
    /// <summary>The answer, or null when the request expired.</summary>
    public async Task<InputAnswer?> AskAsync(InputRequestDraft draft, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.WaitingTaskId is not null)
        {
            throw new ArgumentException("In-process requests have no waiting task.", nameof(draft));
        }
        var now = time.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The waiter exists before the request does, so an answer can never find nobody waiting.
        var wait = waiters.WaitAsync(id, stop.Token);
        try
        {
            await harness.CommitAsync(tx => InputRequestCommits.Create(tx, draft with { ExpiresAt = draft.ExpiresAt ?? now + timeout }, now, id), ct);
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
        var reference = new InputRequestRef(id, draft.AgentId, draft.ThreadId, draft.RunId);
        try
        {
            return await wait.WaitAsync(timeout, time, ct);
        }
        catch (TimeoutException)
        {
            await EndAsync(reference, InputRequestStatus.Expired, InputAnsweredBy.Timeout);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await EndAsync(reference, InputRequestStatus.Cancelled, InputAnsweredBy.Cancelled);
            throw;
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    private async Task EndAsync(InputRequestRef reference, InputRequestStatus status, InputAnsweredBy by)
    {
        try
        {
            var answer = new InputAnswer(System.Text.Json.JsonSerializer.SerializeToElement(new { ended = status.ToString() }), by, null);
            await harness.CommitAsync(tx => InputRequestCommits.Resolve(tx, reference, status, answer, time.GetUtcNow()), CancellationToken.None);
        }
        catch (DurableCommitException)
        {
            // The user answered at the same moment; that answer stands.
        }
    }
}
