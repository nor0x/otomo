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
    public Task<InputAnswer?> AskAsync(InputRequestDraft draft, TimeSpan timeout, CancellationToken ct) => AskAsync(draft, timeout, also: null, ct);

    /// <summary>
    /// Like <see cref="AskAsync(InputRequestDraft, TimeSpan, CancellationToken)"/>; <paramref name="also"/> adds to the commit
    /// that creates the request (it gets the request's ID), e.g. a state doc that remembers it.
    /// </summary>
    public async Task<InputAnswer?> AskAsync(InputRequestDraft draft, TimeSpan timeout, Action<CommitBuilder, Guid>? also, CancellationToken ct)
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
            await harness.CommitAsync(tx =>
            {
                InputRequestCommits.Create(tx, draft with { ExpiresAt = draft.ExpiresAt ?? now + timeout }, now, id);
                also?.Invoke(tx, id);
            }, ct);
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
        var reference = new InputRequestRef(id, draft.AgentId, draft.ThreadId, draft.RunId);
        return await AwaitAsync(wait, reference, timeout, stop, ct);
    }

    /// <summary>
    /// Waits again for a pending request whose asker went away (a server restart ended its wait), e.g. when the same prompt
    /// comes again. Null when it expires meanwhile.
    /// </summary>
    public async Task<InputAnswer?> RejoinAsync(InputRequestRef reference, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wait = waiters.WaitAsync(reference.Id, stop.Token);
        var left = (expiresAt ?? time.GetUtcNow() + TimeSpan.FromMinutes(30)) - time.GetUtcNow();
        return await AwaitAsync(wait, reference, left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1), stop, ct);
    }

    private async Task<InputAnswer?> AwaitAsync(Task<InputAnswer> wait, InputRequestRef reference, TimeSpan timeout, CancellationTokenSource stop, CancellationToken ct)
    {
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
