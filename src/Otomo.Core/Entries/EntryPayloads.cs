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
    Guid StepId);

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
public sealed record ErrorPayload(string Code, string Message, bool Retryable, string? Action = null);

/// <summary>Raw event from an external CLI that has no better mapping (spec 08).</summary>
public sealed record ExternalEventPayload(string Source, JsonElement Event);
