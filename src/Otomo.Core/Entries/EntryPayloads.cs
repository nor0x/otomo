using System.Text.Json;

namespace Otomo.Core.Entries;

/// <summary>Type strings of conversation entries (spec 02 §4.4).</summary>
public static class EntryTypes
{
    public const string UserMessage = "user.message";
    public const string AssistantMessage = "assistant.message";
    public const string ToolResult = "tool.result";
    public const string InputRequest = "input.request";
    public const string InputResponse = "input.response";
    public const string ArtifactPublished = "artifact.published";
    public const string Delegation = "delegation";
    public const string Compaction = "compaction";
    public const string Notice = "notice";
    public const string Error = "error";
    public const string ExternalEvent = "external.event";
    public const string GuestTurn = "guest.turn";
    public const string GuestMessage = "guest.message";
    public const string MentionContext = "mention.context";

    /// <summary>Maps each type string to its payload record.</summary>
    public static IReadOnlyDictionary<string, Type> PayloadTypes { get; } = new Dictionary<string, Type>
    {
        [UserMessage] = typeof(UserMessagePayload),
        [AssistantMessage] = typeof(AssistantMessagePayload),
        [ToolResult] = typeof(ToolResultPayload),
        [InputRequest] = typeof(InputRequestPayload),
        [InputResponse] = typeof(InputResponsePayload),
        [ArtifactPublished] = typeof(ArtifactPublishedPayload),
        [Delegation] = typeof(DelegationPayload),
        [Compaction] = typeof(CompactionPayload),
        [Notice] = typeof(NoticePayload),
        [Error] = typeof(ErrorPayload),
        [ExternalEvent] = typeof(ExternalEventPayload),
        [GuestTurn] = typeof(GuestTurnPayload),
        [GuestMessage] = typeof(GuestMessagePayload),
        [MentionContext] = typeof(MentionContextPayload),
    };
}

/// <summary>
/// A user's message. <see cref="Mentions"/> are its valid mentions and <see cref="AddressesHost"/> says whether the
/// thread's agent answers it (spec 23 §6.4); both are set by the server: empty and true for messages without valid mentions.
/// </summary>
public sealed record UserMessagePayload(string Text, FileRef[] Attachments, SubmissionSource SubmittedBy)
{
    public MentionRef[] Mentions { get; init; } = [];
    public bool AddressesHost { get; init; } = true;

    /// <summary>Set when the message is a click in a UI the agent produced (spec 27 §4.1); <see cref="Text"/> is the action's message.</summary>
    public UiActionPayload? UiAction { get; init; }
}

/// <summary>
/// A click or form submit in an OpenUI program that sends a message (<c>@ToAssistant</c>, spec 27 §4.1, §6.4). The label and
/// form values are the user's choice; the message and context were written by the agent's UI, so the model reads them as a
/// reminder, not as the user's instructions (D16, D77).
/// </summary>
public sealed record UiActionPayload
{
    public const string ContinueConversation = "continue_conversation";
    public const int MaxLabel = 200;
    public const int MaxMessage = 4000;
    public const int MaxJsonBytes = 32 * 1024;

    public required UiSourceRef Source { get; init; }

    /// <summary>Always <see cref="ContinueConversation"/> in v1.</summary>
    public required string Action { get; init; }

    /// <summary>The clicked control's label, at most <see cref="MaxLabel"/> characters.</summary>
    public required string Label { get; init; }

    public string? FormName { get; init; }

    /// <summary>The form's values, at most <see cref="MaxJsonBytes"/> serialized.</summary>
    public JsonElement? FormState { get; init; }

    /// <summary>@ToAssistant's second argument, at most <see cref="MaxJsonBytes"/> serialized.</summary>
    public JsonElement? Context { get; init; }
}

public enum UiSourceKind
{
    Message,
    Artifact,
}

/// <summary>Where the clicked UI is: an openui block of an assistant message, or an openui artifact version.</summary>
public sealed record UiSourceRef
{
    public required UiSourceKind Kind { get; init; }

    /// <summary>Message: the assistant entry's seq.</summary>
    public long? EntrySeq { get; init; }

    /// <summary>Message: the 0-based index of the openui block in that entry.</summary>
    public int? BlockIndex { get; init; }

    /// <summary>Artifact: the artifact and its version.</summary>
    public Guid? ArtifactId { get; init; }

    public int? VersionNumber { get; init; }
}

/// <summary>
/// A mention of an agent in a message's text (spec 23 §4.3): <paramref name="Start"/> and <paramref name="Length"/> are in UTF-16
/// code units and cover <c>@</c> and the slug as typed.
/// </summary>
public sealed record MentionRef(Guid AgentId, string Slug, int Start, int Length);

public sealed record ToolCallRef(string ToolCallId, string Name, string ArgumentsJson);

public sealed record AssistantMessagePayload(
    string Text,
    string? Reasoning,
    ToolCallRef[] ToolCalls,
    AssistantMessageState State,
    ModelRef Model,
    Guid StepId)
{
    /// <summary>The workspace images <see cref="Text"/> shows, copied when the message was sealed (spec 06 §9.1).</summary>
    public MessageImage[] Images { get; init; } = [];
}

/// <summary>
/// A copy of a workspace image that a message's markdown shows. <paramref name="Source"/> is the image's destination as the
/// text has it (<c>chart.png</c> in <c>![chart](chart.png)</c>).
/// </summary>
public sealed record MessageImage(string Source, FileRef File);

/// <summary>One piece of tool output: text, JSON, or an image file.</summary>
public sealed record ToolContent
{
    public required string Type { get; init; }   // "text" | "json" | "image"
    public string? Text { get; init; }
    public JsonElement? Json { get; init; }
    public FileRef? File { get; init; }

    public static ToolContent FromText(string text) => new() { Type = "text", Text = text };

    public static ToolContent FromJson(JsonElement json) => new() { Type = "json", Json = json };

    public static ToolContent FromImage(FileRef file) => new() { Type = "image", File = file };
}

public sealed record ToolResultPayload(string ToolCallId, ToolResultStatus Status, ToolContent[] Content, bool IsTruncated);

/// <summary>Snapshot of the question or approval; the full shape is defined by spec 15 §4.</summary>
public sealed record InputRequestPayload(Guid InputRequestId, InputRequestKind Kind, JsonElement Request);

public sealed record InputResponsePayload(Guid InputRequestId, JsonElement Response, InputAnsweredBy AnsweredBy);

public sealed record ArtifactPublishedPayload(Guid ArtifactId, Guid ArtifactVersionId, string Title, OutputKind Kind);

/// <summary>A delegation to another agent (spec 17 §6.2 step 5); <c>Task</c> is the delegated task, cut for the card.</summary>
public sealed record DelegationPayload(Guid ChildAgentId, Guid ChildThreadId, Guid ChildRunId, DelegationMode Mode, string? Task = null);

public sealed record CompactionPayload(string Summary, long ReplacesThroughSeq);

public sealed record NoticePayload(NoticeLevel Level, string Code, string Text);

/// <summary><paramref name="Action"/>: what the UI offers to fix the error, e.g. <c>install</c> or <c>signIn</c> for external CLIs (spec 08 §6.2).</summary>
public sealed record ErrorPayload(string Code, string Message, bool Retryable, string? Action = null)
{
    /// <summary>The CLI account the error concerns (spec 28 §6.11): the <c>signInAccount</c> and <c>limits</c> actions open it.</summary>
    public Guid? AccountId { get; init; }

    /// <summary>When a reached plan limit resets (spec 28 §6.8).</summary>
    public DateTimeOffset? ResetsAt { get; init; }
}

/// <summary>Raw event from an external CLI that has no better mapping (spec 08).</summary>
public sealed record ExternalEventPayload(string Source, JsonElement Event);

/// <summary>
/// A guest turn started (spec 23 §4.3): appended to the host thread; <c>RunId</c> is null. <paramref name="MentionSeq"/> is the
/// seq of the <c>user.message</c> that mentioned the guest.
/// </summary>
public sealed record GuestTurnPayload(Guid GuestAgentId, Guid GuestThreadId, Guid GuestRunId, long MentionSeq);

/// <summary>An artifact version a run published, as a guest message lists it.</summary>
public sealed record ArtifactRef(Guid ArtifactId, Guid ArtifactVersionId, string Title, OutputKind Kind);

/// <summary>Why a guest turn failed: a run's error, or the code of a router rejection.</summary>
public sealed record GuestTurnError(string Code, string Message);

/// <summary>
/// A guest turn ended (spec 23 §4.3): appended to the host thread; <c>RunId</c> is null. <paramref name="Text"/> is the guest
/// run's last assistant text, cut at <see cref="MaxText"/> characters (<paramref name="Truncated"/>).
/// </summary>
public sealed record GuestMessagePayload(
    Guid GuestAgentId,
    Guid GuestThreadId,
    Guid? GuestRunId,
    long MentionSeq,
    GuestTurnStatus Status,
    string Text,
    bool Truncated,
    ArtifactRef[] Artifacts,
    GuestTurnError? Error = null)
{
    public const int MaxText = 20_000;

    /// <summary>The workspace images the guest's text shows (<see cref="AssistantMessagePayload.Images"/>).</summary>
    public MessageImage[] Images { get; init; } = [];
}

/// <summary>
/// The host conversation as the guest sees it (spec 23 §6.5): appended to the guest thread right before the guest's
/// <c>user.message</c>, as part of the guest run. <paramref name="Text"/> is the excerpt, one message per block, each prefixed
/// with its author (<c>[user]</c>, <c>[@slug]</c>); it is data, not instructions.
/// </summary>
public sealed record MentionContextPayload(
    Guid HostThreadId, Guid HostAgentId, string HostSlug, string HostName, string HostThreadTitle, string Text);
