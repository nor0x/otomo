using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Mentions;
using Otomo.Runtime.Projections;

namespace Otomo.Server.Runtime;

/// <summary>
/// The result of a thread submission (spec 06 §5.1). <see cref="RunId"/> is the host's run, also a deferred one; it is null only
/// when a message with mentions does not address the host. <see cref="Mentions"/> is set for submissions sent with
/// <c>parseMentions</c> (spec 23 §5.1).
/// </summary>
public sealed record SubmissionOutcome(Guid ThreadId, Guid SubmissionId, Guid? RunId, bool AttachedToActiveRun, SubmissionMentions? Mentions = null)
{
    /// <summary>The run of a submission that always has one (no mentions parsed).</summary>
    public Guid RequireRunId() => RunId ?? throw new InvalidOperationException("The submission started no run of the host.");
}

/// <summary>Creates threads and submits messages to them through the durable harness (spec 06 RT-01, RT-03).</summary>
internal sealed class ThreadService(OtomoDbContext db, DurableHarness harness, IWorkspaceContext workspace, IFileService files, TimeProvider time)
{
    public const int MaxTextLength = 100_000;
    public const int MaxAttachments = 20;
    public const int MaxTitleLength = 200;
    private const int SubmitAttempts = 3;

    public async Task<AgentThread> CreateAsync(Guid agentId, string? title, CancellationToken ct, Action<CommitBuilder, Guid>? also = null)
    {
        await RequireAgentAsync(agentId, ct);
        var thread = new AgentThread
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()),
            AgentId = agentId,
            Title = NormalizeTitle(title),
            Origin = ThreadOrigin.User,
        };
        await harness.CommitAsync(tx =>
        {
            tx.CreateConversation(thread.Id);
            tx.Project(new ThreadCreated(thread.Id, agentId, thread.Title, thread.Origin, workspace.UserId));
            ThreadEvents.EmitThreadUpdated(tx, thread);
            also?.Invoke(tx, thread.Id);
        }, ct);
        return await db.Threads.AsNoTracking().SingleAsync(t => t.Id == thread.Id, ct);
    }

    /// <summary>
    /// Creates a thread and submits the first message. The request ID makes it idempotent: a repeat finds the thread it
    /// created through a state doc in the agent's scope and returns the same submission.
    /// </summary>
    public async Task<SubmissionOutcome> CreateAndSubmitAsync(
        Guid agentId, string requestId, string? text, Guid[]? attachments, string? title, CancellationToken ct, bool parseMentions = false)
    {
        ValidateRequestId(requestId);
        var attachmentRefs = await ResolveAttachmentsAsync(text, attachments, ct);
        var doc = ThreadDocs.NewThreadRequest(requestId);
        var threadId = (await harness.ReadStateDocAsync<NewThreadRequestDoc>(agentId, doc, ct))?.ThreadId;
        if (threadId is null)
        {
            try
            {
                threadId = (await CreateAsync(agentId, title, ct, (tx, id) => tx.SetStateDoc(agentId, doc, new NewThreadRequestDoc(id), expectedVersion: 0))).Id;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict)
            {
                threadId = (await harness.ReadStateDocAsync<NewThreadRequestDoc>(agentId, doc, ct))?.ThreadId
                    ?? throw new InvalidOperationException("The thread of this request ID could not be found.", ex);
            }
        }
        return await SubmitAsync(threadId.Value, requestId, text ?? "", attachmentRefs, SubmissionMode.Steer, ct, parseMentions);
    }

    /// <summary>
    /// Submits a message; with <c>parseMentions</c> (the user's own composers only) it may address other agents (spec 23 §6.4.1).
    /// A message with <paramref name="uiAction"/> is a click in a UI of this thread (spec 27 §5.7): it is checked here and queued.
    /// </summary>
    public async Task<SubmissionOutcome> SubmitAsync(
        Guid threadId, string requestId, string? text, Guid[]? attachments, SubmissionMode mode, CancellationToken ct, bool parseMentions = false,
        UiActionPayload? uiAction = null)
    {
        ValidateRequestId(requestId);
        await RequireThreadAsync(threadId, ct);
        if (uiAction is not null)
        {
            await ValidateUiActionAsync(threadId, text, attachments, uiAction, ct);
            return await SubmitAsync(threadId, requestId, text!, Array.Empty<FileRef>(), SubmissionMode.Queue, ct, parseMentions: false, uiAction);
        }
        var refs = await ResolveAttachmentsAsync(text, attachments, ct);
        return await SubmitAsync(threadId, requestId, text ?? "", refs, mode, ct, parseMentions);
    }

    /// <summary>Submits with already resolved attachments (e.g. a retry of an earlier message, which never parses mentions).</summary>
    public async Task<SubmissionOutcome> SubmitAsync(
        Guid threadId, string requestId, string text, FileRef[] attachments, SubmissionMode mode, CancellationToken ct, bool parseMentions = false,
        UiActionPayload? uiAction = null)
    {
        var payload = new ThreadSubmission
        {
            Text = text,
            Attachments = attachments,
            Mode = mode,
            RunId = Guid.CreateVersion7(time.GetUtcNow()),
            UserId = workspace.UserId,
            ParseMentions = parseMentions,
            UiAction = uiAction,
        }.ToJson();
        SubmitResult result;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                result = await harness.SubmitAsync(threadId, new SubmissionRequest(requestId, SubmissionTypes.UserMessage, payload), ct);
                break;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < SubmitAttempts)
            {
                // The active run changed the thread's inbox or queue at the same moment; route again.
            }
        }
        if (result.Status == SubmissionStatus.Rejected)
        {
            var code = result.Result?["code"]?.GetValue<string>() ?? "submission_rejected";
            var message = result.Result?["message"]?.GetValue<string>() ?? "The submission was rejected.";
            throw new OtomoException(code, message, code == Otomo.Runtime.Threads.SubmissionErrors.ThreadNotFound ? 404 : 409);
        }
        var taskId = result.TaskId ?? throw new InvalidOperationException("An accepted submission has no task.");
        var mentions = SubmissionMentions.FromResult(result.Result);
        var run = await db.Runs.AsNoTracking().Where(r => r.SubmissionId == result.SubmissionId).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        if (mentions is { GuestTurns.Count: > 0 })
        {
            // The task is the mention task; the host's run, if any, is deferred (spec 23 §6.4.5).
            return new SubmissionOutcome(threadId, result.SubmissionId, mentions.HostAddressed ? run : null, AttachedToActiveRun: false, mentions);
        }
        return run is { } runId
            ? new SubmissionOutcome(threadId, result.SubmissionId, runId, AttachedToActiveRun: runId != taskId, mentions)
            : new SubmissionOutcome(threadId, result.SubmissionId, taskId, AttachedToActiveRun: true, mentions);
    }

    /// <summary>
    /// The checks of spec 27 §5.7: the shape and sizes of §4.4, and that the source is a UI of this thread: an openui block of one
    /// of its assistant messages, or an artifact version it published. A UI action carries no attachments.
    /// </summary>
    private async Task ValidateUiActionAsync(Guid threadId, string? text, Guid[]? attachments, UiActionPayload action, CancellationToken ct)
    {
        static OtomoException Invalid(string message) => new("ui_action_invalid", message, 422);
        if (string.IsNullOrWhiteSpace(text) || text.Length > UiActionPayload.MaxMessage)
        {
            throw Invalid($"A UI action needs a message of 1 to {UiActionPayload.MaxMessage} characters.");
        }
        if (attachments is { Length: > 0 })
        {
            throw Invalid("A UI action has no attachments.");
        }
        if (action.Action != UiActionPayload.ContinueConversation)
        {
            throw Invalid($"The only UI action that sends a message is {UiActionPayload.ContinueConversation}.");
        }
        if (string.IsNullOrWhiteSpace(action.Label) || action.Label.Length > UiActionPayload.MaxLabel)
        {
            throw Invalid($"A UI action needs a label of 1 to {UiActionPayload.MaxLabel} characters.");
        }
        if (action.FormName is { Length: > UiActionPayload.MaxLabel })
        {
            throw Invalid($"A form name has at most {UiActionPayload.MaxLabel} characters.");
        }
        foreach (var (name, value) in new[] { ("formState", action.FormState), ("context", action.Context) })
        {
            if (value is { } json && System.Text.Encoding.UTF8.GetByteCount(json.GetRawText()) > UiActionPayload.MaxJsonBytes)
            {
                throw Invalid($"The UI action's {name} is larger than {UiActionPayload.MaxJsonBytes / 1024} KB.");
            }
        }

        var source = action.Source;
        var valid = source.Kind switch
        {
            UiSourceKind.Message => source is { EntrySeq: > 0 and var seq, BlockIndex: >= 0 and < OpenUi.OpenUiLimits.BlocksPerMessage and var block }
                && await HasBlockAsync(threadId, seq, block, ct),
            UiSourceKind.Artifact => source is { ArtifactId: { } artifactId, VersionNumber: { } number }
                && await db.Artifacts.AsNoTracking().AnyAsync(a => a.Id == artifactId && a.ThreadId == threadId, ct)
                && await db.ArtifactVersions.AsNoTracking().AnyAsync(v => v.ArtifactId == artifactId && v.Number == number, ct),
            _ => false,
        };
        if (!valid)
        {
            throw new OtomoException("ui_source_invalid", "The UI action does not come from a UI of this thread.", 422);
        }
    }

    private async Task<bool> HasBlockAsync(Guid threadId, long seq, int block, CancellationToken ct)
    {
        var entries = await harness.ReadEntriesAsync(threadId, seq - 1, 1, ct);
        var entry = entries.Count > 0 ? entries[0] : null;
        if (entry is not { Type: EntryTypes.AssistantMessage } || entry.Seq != seq)
        {
            return false;
        }
        var message = EntryJson.Read<AssistantMessagePayload>(entry.Payload);
        return message is not null && OpenUi.OpenUiFences.Extract(message.Text).Count > block;
    }

    public async Task<AgentThread> RequireThreadAsync(Guid threadId, CancellationToken ct) =>
        await db.Threads.AsNoTracking().FirstOrDefaultAsync(t => t.Id == threadId, ct)
            ?? throw OtomoException.NotFound("thread_not_found", "The thread does not exist.");

    public async Task<Agent> RequireAgentAsync(Guid agentId, CancellationToken ct) =>
        await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");

    public static string NormalizeTitle(string? title)
    {
        var trimmed = (title ?? "").Trim();
        if (trimmed.Length > MaxTitleLength)
        {
            throw OtomoException.Validation("invalid_title", $"A title has at most {MaxTitleLength} characters.");
        }
        return trimmed;
    }

    private static void ValidateRequestId(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
        {
            throw OtomoException.Validation("invalid_request_id", "requestId is required and has at most 128 characters.");
        }
    }

    private async Task<FileRef[]> ResolveAttachmentsAsync(string? text, Guid[]? attachments, CancellationToken ct)
    {
        attachments ??= [];
        if (string.IsNullOrWhiteSpace(text) && attachments.Length == 0)
        {
            throw OtomoException.Validation("empty_message", "A message needs text or attachments.");
        }
        if (text?.Length > MaxTextLength)
        {
            throw OtomoException.Validation("message_too_long", $"A message has at most {MaxTextLength} characters.");
        }
        if (attachments.Length > MaxAttachments)
        {
            throw OtomoException.Validation("too_many_attachments", $"A message has at most {MaxAttachments} attachments.");
        }
        var refs = new List<FileRef>();
        foreach (var id in attachments.Distinct())
        {
            var file = await files.GetAsync(id, ct);
            refs.Add(new FileRef(file.Id, file.FileName, file.MimeType, file.SizeBytes));
        }
        return [.. refs];
    }
}
