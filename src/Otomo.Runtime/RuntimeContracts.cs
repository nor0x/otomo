using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;

namespace Otomo.Runtime;

/// <summary>Names of the conversation state docs the runtime keeps per thread (spec 06 §4).</summary>
public static class ThreadDocs
{
    /// <summary>The run that is active on the thread: <see cref="ActiveRunDoc"/>.</summary>
    public const string ActiveRun = "thread.activeRun";

    /// <summary>Steering messages the active run has not given to the model yet: <see cref="InboxDoc"/>.</summary>
    public const string Inbox = "thread.inbox";

    /// <summary>Messages queued behind the active run: <see cref="QueueDoc"/>.</summary>
    public const string Queue = "thread.queue";

    /// <summary>The plan from <c>update_plan</c>: <see cref="PlanDoc"/>.</summary>
    public const string Plan = "thread.plan";

    /// <summary>The agent version of the thread's last run: <see cref="AgentVersionDoc"/>.</summary>
    public const string AgentVersion = "thread.agentVersion";

    /// <summary>The latest compaction: <see cref="CompactionDoc"/>.</summary>
    public const string Compaction = "thread.compaction";

    /// <summary>Set once a title task was started for the thread.</summary>
    public const string TitleRequested = "thread.titleRequested";

    /// <summary>Allow patterns remembered with "Approve for this thread" (spec 15 §6.3): <c>ThreadApprovalsDoc</c>.</summary>
    public const string Approvals = "thread.approvals";

    /// <summary>
    /// Doc in the agent's scope that maps the request ID of "create a thread and submit" to the thread it created, so the
    /// request stays idempotent (spec 06 §5.1).
    /// </summary>
    public static string NewThreadRequest(string requestId) => "newThread:" + requestId;
}

public sealed record ActiveRunDoc(Guid RunId);

/// <summary>Entry IDs of steering messages (the entries exist already; spec 06 §5.2).</summary>
public sealed record InboxDoc(List<Guid> EntryIds);

public sealed record QueueDoc(List<QueuedRun> Items);

/// <summary>
/// A message waiting for the active run to end. Its run row exists with status <c>Queued</c>. A job's run keeps its parent
/// task, job run and output type override until it starts (D26).
/// </summary>
public sealed record QueuedRun(
    Guid RunId, Guid SubmissionId, Guid EntryId, RunOrigin Origin, Guid? UserId, Guid? ParentRunId,
    Guid? ParentTaskId = null, Guid? JobRunId = null, Guid? OutputTypeId = null);

public enum PlanItemStatus { Pending, InProgress, Done }

public sealed record PlanItem(string Text, PlanItemStatus Status);

public sealed record PlanDoc(List<PlanItem> Items, DateTimeOffset UpdatedAt);

public sealed record AgentVersionDoc(Guid AgentVersionId, int Number);

public sealed record CompactionDoc(Guid EntryId, long ReplacesThroughSeq);

public sealed record NewThreadRequestDoc(Guid ThreadId);

/// <summary>Submission types a thread accepts (spec 06 §5.2).</summary>
public static class SubmissionTypes
{
    public const string UserMessage = "user.message";
    public const string JobPrompt = "job.prompt";
    public const string DelegationPrompt = "delegation.prompt";
    public const string WebhookPrompt = "webhook.prompt";

    /// <summary>A guest's prompt from the mention task (spec 23 §6.5): the user's message, queued in the guest thread.</summary>
    public const string MentionPrompt = "mention.prompt";

    /// <summary>Starts (or queues) a deferred host run after its guests answered (spec 23 §6.5 <c>finish</c>); appends no entry.</summary>
    public const string HostResume = "host.resume";

    public static bool IsKnown(string type) => type is UserMessage or JobPrompt or DelegationPrompt or WebhookPrompt or MentionPrompt or HostResume;

    public static SubmissionSource SourceOf(string type) => type switch
    {
        JobPrompt => SubmissionSource.Job,
        DelegationPrompt => SubmissionSource.Agent,
        WebhookPrompt => SubmissionSource.Webhook,
        _ => SubmissionSource.User,
    };

    public static SubmissionMode DefaultMode(string type) => type == UserMessage ? SubmissionMode.Steer : SubmissionMode.Queue;

    public static RunOrigin OriginOf(string type) => type switch
    {
        JobPrompt => RunOrigin.Job,
        DelegationPrompt => RunOrigin.Delegation,
        WebhookPrompt => RunOrigin.Webhook,
        MentionPrompt => RunOrigin.Mention,
        _ => RunOrigin.User,
    };
}

public enum SubmissionMode { Steer, Queue }

/// <summary>
/// The payload of a thread submission. <see cref="RunId"/> is chosen by the caller and used if the submission starts or
/// queues a run, so the caller can report it (it is also the run task's ID).
/// </summary>
public sealed record ThreadSubmission
{
    public string Text { get; init; } = "";
    public FileRef[] Attachments { get; init; } = [];
    /// <summary>Null: <see cref="SubmissionMode.Steer"/> for user messages, <see cref="SubmissionMode.Queue"/> for the other types (spec 06 §5.2).</summary>
    public SubmissionMode? Mode { get; init; }
    public Guid RunId { get; init; }
    public Guid? UserId { get; init; }
    public Guid? ParentRunId { get; init; }

    /// <summary>The task the run's task is a child of: the job run task of a job's run (D26).</summary>
    public Guid? ParentTaskId { get; init; }

    /// <summary>The job run this run belongs to (<c>Run.JobRunId</c>).</summary>
    public Guid? JobRunId { get; init; }

    /// <summary>A job's output type override: the run uses it instead of the agent's (spec 16 §6.4).</summary>
    public Guid? OutputTypeId { get; init; }

    /// <summary>
    /// Parse <c>@slug</c> mentions (spec 23 §6.4.1). Only honored for <see cref="SubmissionTypes.UserMessage"/> submissions
    /// that the API received with <c>parseMentions: true</c>; never set for retries, jobs, webhooks or delegation.
    /// </summary>
    public bool ParseMentions { get; init; }

    /// <summary>A <see cref="SubmissionTypes.MentionPrompt"/>'s excerpt of the host conversation, appended before the message.</summary>
    public MentionContextPayload? MentionContext { get; init; }

    /// <summary>A click in a UI the agent produced (spec 27 §6.4); checked by the messages endpoint. Such a message is always queued.</summary>
    public UiActionPayload? UiAction { get; init; }

    /// <summary>A <see cref="SubmissionTypes.HostResume"/>'s mention message, whose run (<see cref="RunId"/>) it starts.</summary>
    public Guid? EntryId { get; init; }

    /// <summary>A <see cref="SubmissionTypes.HostResume"/>'s mention task: a stopped task starts no host run.</summary>
    public Guid? MentionTaskId { get; init; }

    public JsonObject ToJson() => (JsonObject)JsonSerializer.SerializeToNode(this, OtomoJson.Options)!;

    public static ThreadSubmission FromJson(JsonObject payload) =>
        payload.Deserialize<ThreadSubmission>(OtomoJson.Options) ?? throw new InvalidOperationException("The submission payload is empty.");
}

/// <summary>Realtime topics (spec 03 §5.7); the server's hub uses the same strings.</summary>
public static class RuntimeTopics
{
    public const string Workspace = "workspace";

    public static string Thread(Guid id) => $"thread:{id}";

    public static string Run(Guid id) => $"run:{id}";

    public static string Agent(Guid id) => $"agent:{id}";
}

/// <summary>Event types the runtime emits (spec 03 §5.7).</summary>
public static class RuntimeEvents
{
    public const string EntryAppended = "entry.appended";
    public const string EntryUpdated = "entry.updated";
    public const string EntryDelta = "entry.delta";
    public const string RunStatus = "run.status";
    public const string ToolCallStatus = "toolCall.status";
    public const string ToolCallProgress = "toolCall.progress";
    public const string ThreadUpdated = "thread.updated";
    public const string NotificationCreated = "notification.created";
}

/// <summary>A transcript entry as the API and events show it (spec 06 §5.1).</summary>
public sealed record EntryDto(Guid Id, long Seq, string Type, EntryState State, Guid? RunId, DateTimeOffset CreatedAt, JsonElement Payload)
{
    public static EntryDto From(EntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new EntryDto(entry.Id, entry.Seq, entry.Type, entry.State, entry.RunId, entry.CreatedAt, ToElement(entry.Payload));
    }

    public static JsonElement ToElement(JsonNode? node) => JsonSerializer.SerializeToElement(node, OtomoJson.Options);
}

public sealed record EntryEventData(Guid ThreadId, long Seq, EntryDto Entry);

public sealed record RunStatusEventData(Guid RunId, Guid ThreadId, Guid AgentId, RunStatus Status, string? ErrorCode = null, string? ErrorMessage = null);

public sealed record ToolCallStatusEventData(Guid ToolCallId, Guid RunId, ToolCallStatus Status);

public sealed record ToolCallProgressEventData(Guid ToolCallId, Guid RunId, string Message);

public sealed record ThreadUpdatedEventData(Guid ThreadId, Guid AgentId, string Title, DateTimeOffset? LastEntryAt, bool Archived);

/// <summary>Serialization of entry payloads (camelCase, enums as strings).</summary>
public static class EntryJson
{
    public static JsonNode ToNode<T>(T payload) =>
        JsonSerializer.SerializeToNode(payload, OtomoJson.Options) ?? throw new ArgumentException("The payload serializes to null.", nameof(payload));

    public static T? Read<T>(JsonNode? payload) => payload is null ? default : payload.Deserialize<T>(OtomoJson.Options);
}
