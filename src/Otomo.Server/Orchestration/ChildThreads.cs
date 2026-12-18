using Microsoft.Extensions.DependencyInjection;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime;
using Otomo.Runtime.Projections;

namespace Otomo.Server.Orchestration;

/// <summary>Threads and submissions that agents start on other agents (spec 17 §6.2): delegations and <c>send_message</c>.</summary>
internal static class ChildThreads
{
    private const int SubmitAttempts = 5;

    /// <summary>Creates the thread (<c>Origin = Delegation</c>, with its <c>ParentThreadId</c>) in its own commit.</summary>
    public static Task CreateAsync(IServiceProvider services, AgentThread thread, CancellationToken ct) =>
        services.GetRequiredService<DurableHarness>().CommitAsync(tx =>
        {
            tx.CreateConversation(thread.Id);
            tx.Project(new ThreadCreated(thread.Id, thread.AgentId, thread.Title, thread.Origin, null, thread.ParentThreadId));
            ThreadEvents.EmitThreadUpdated(tx, thread);
        }, ct);

    /// <summary>
    /// Submits a <c>delegation.prompt</c> through the thread's router, the only way runs start (idempotent by
    /// <paramref name="requestId"/>). Null when it was accepted (now or by an earlier try); otherwise why it was rejected.
    /// </summary>
    public static async Task<string?> SubmitAsync(IServiceProvider services, Guid threadId, string requestId, ThreadSubmission submission, CancellationToken ct)
    {
        var harness = services.GetRequiredService<DurableHarness>();
        var payload = submission.ToJson();
        SubmitResult result;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                result = await harness.SubmitAsync(threadId, new SubmissionRequest(requestId, SubmissionTypes.DelegationPrompt, payload), ct);
                break;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < SubmitAttempts)
            {
                // The thread's state changed at the same moment; route again.
            }
        }
        return result.Status == SubmissionStatus.Rejected
            ? result.Result?["message"]?.GetValue<string>() ?? "The other agent's thread rejected the message."
            : null;
    }
}
