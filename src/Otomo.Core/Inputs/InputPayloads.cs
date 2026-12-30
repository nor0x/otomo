using System.Text.Json;
using System.Text.Json.Serialization;

namespace Otomo.Core.Inputs;

// The payloads of input requests and their answers (spec 15 §4). They are stored as JSON in InputRequest.Payload /
// InputRequest.Response and shown by the chat cards and the inbox.

/// <summary>Where a question comes from.</summary>
public static class QuestionSources
{
    public const string AskUser = "ask_user";
    public const string McpElicitation = "mcp_elicitation";
    public const string Bridge = "bridge";
}

public sealed record QuestionOption(string Id, string Label, string? Description = null);

/// <summary>A question from the agent (<c>ask_user</c>), an MCP server (elicitation) or a sandbox process (<c>otomo ask</c>).</summary>
public sealed record QuestionPayload
{
    public string Kind { get; init; } = nameof(InputRequestKind.Question);

    /// <summary>Markdown.</summary>
    public string Prompt { get; init; } = "";
    public QuestionOption[]? Options { get; init; }
    public bool MultiSelect { get; init; }
    public bool AllowFreeText { get; init; } = true;

    /// <summary>A JSON Schema object: the answer is a form (flat or one level nested).</summary>
    public JsonElement? Schema { get; init; }

    /// <summary>Used when the question times out.</summary>
    public QuestionResponse? DefaultResponse { get; init; }
    public int? TimeoutMinutes { get; init; }

    /// <summary>One of <see cref="QuestionSources"/>.</summary>
    public string Source { get; init; } = QuestionSources.AskUser;

    /// <summary>An OpenUI program shown with the question (spec 27 §5.5); exclusive with options and schema.</summary>
    public QuestionUi? Ui { get; init; }
}

/// <summary>A question's UI: the program (at most 64 KB) and the version of otomo's library it was written for.</summary>
public sealed record QuestionUi(string Program, int LibraryVersion);

/// <summary>
/// The answer from a question's UI (spec 27 §5.5): what <c>@ToAssistant</c> sends, with the limits of
/// <see cref="Entries.UiActionPayload"/>.
/// </summary>
public sealed record QuestionUiAnswer
{
    public string Label { get; init; } = "";
    public string Message { get; init; } = "";
    public string? FormName { get; init; }
    public JsonElement? FormState { get; init; }
    public JsonElement? Context { get; init; }
}

/// <summary>A tool call that waits for the user's approval.</summary>
public sealed record ApprovalPayload
{
    public string Kind { get; init; } = nameof(InputRequestKind.Approval);
    public string ToolName { get; init; } = "";
    public ToolSource ToolSource { get; init; }

    /// <summary>The exact arguments that run when the call is approved (spec 15 §8).</summary>
    public JsonElement Arguments { get; init; }
    public string? ApprovalKey { get; init; }

    /// <summary><c>ReadOnly</c>, <c>Write</c>, <c>External</c> or <c>Destructive</c>.</summary>
    public string Risk { get; init; } = "Write";

    /// <summary>Why the user is asked, e.g. "Policy: ask before write tools."</summary>
    public string Reason { get; init; } = "";

    /// <summary>What the call does in words, from the tool (e.g. which agents it involves, spec 17 §6.3); null when the tool gives none.</summary>
    public string? Summary { get; init; }

    /// <summary>
    /// The document before and after the call, from tools that change one (e.g. <c>update_layout</c>, spec 20 §6.2, D34);
    /// null for other tools. Computed when the approval is asked; the call itself applies its arguments to the document as
    /// it is when it runs.
    /// </summary>
    public ApprovalPreview? Preview { get; init; }

    /// <summary>
    /// The allow patterns that "Approve for this thread" and "Always allow" add: the exact tool name, or <c>tool(key)</c>
    /// with the exact key (one per part of a shell command).
    /// </summary>
    public string[] RememberPatterns { get; init; } = [];

    /// <summary>
    /// The session secrets a <c>shell</c> command references (<c>$NAME</c>, <c>${NAME}</c>) that the thread has for the agent:
    /// the card shows a chip "uses session secret NAME" for each (spec 30 §6.3). Names only, never values.
    /// </summary>
    public string[] SessionSecrets { get; init; } = [];

    /// <summary>
    /// The agent's secret variables (spec 32 §6.3) a <c>shell</c> command references, not overridden by a session secret
    /// of the same name: the card shows a chip "uses agent secret NAME" for each. Names only, never values.
    /// </summary>
    public string[] AgentSecrets { get; init; } = [];
}

/// <summary>A before/after view of the document a call changes (D34). <c>Kind</c> names the document, e.g. <c>layout</c>.</summary>
public sealed record ApprovalPreview(string Kind, JsonElement Before, JsonElement After);

public sealed record QuestionResponse
{
    public string[]? SelectedOptionIds { get; init; }
    public string? Text { get; init; }
    public Dictionary<string, JsonElement>? FormValues { get; init; }

    /// <summary>The answer from the question's UI; only for questions that have one.</summary>
    public QuestionUiAnswer? Ui { get; init; }
}

/// <summary>Serialized as <c>approve</c> / <c>reject</c> (spec 15 §4).</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ApprovalChoice>))]
public enum ApprovalChoice { Approve, Reject }

/// <summary>Serialized as <c>once</c> / <c>thread</c> / <c>always</c> (spec 15 §4).</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ApprovalRemember>))]
public enum ApprovalRemember { Once, Thread, Always }

/// <summary>Enum values as camelCase strings, for JSON shapes the specs define in lowercase.</summary>
public sealed class CamelCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase) where T : struct, Enum;

public sealed record ApprovalResponse
{
    public ApprovalChoice Decision { get; init; }
    public string? Note { get; init; }
    public ApprovalRemember Remember { get; init; } = ApprovalRemember.Once;
}

/// <summary>Where a secret request comes from (spec 30 §4).</summary>
public static class SecretSources
{
    public const string RequestSecret = "request_secret";
    public const string Bridge = "bridge";
}

/// <summary>
/// A request for a session secret (spec 30 §4): the agent names the secret and says why it needs it. The value never
/// appears here or in the response.
/// </summary>
public sealed record SecretPayload
{
    public string Kind { get; init; } = nameof(InputRequestKind.Secret);

    /// <summary>An environment variable name, <c>^[A-Z][A-Z0-9_]{0,63}$</c>, not reserved (spec 30 §6.1).</summary>
    public string Name { get; init; } = "";

    /// <summary>Markdown, at most 1,000 characters, written by the agent: untrusted, shown as the agent's words.</summary>
    public string Reason { get; init; } = "";

    /// <summary>Hosts <c>web_fetch</c> may send the secret to; empty = not usable in <c>web_fetch</c>.</summary>
    public string[] AllowedHosts { get; init; } = [];

    /// <summary>The lifetime the agent asked for; the user can choose another.</summary>
    public int TtlMinutes { get; init; }

    /// <summary>A secret with this name exists and the agent asked to replace it.</summary>
    public bool Replaces { get; init; }

    /// <summary>
    /// The agent has a secret variable with this name in its settings, which the provided value overrides in this
    /// conversation (spec 32 §6.4).
    /// </summary>
    public bool OverridesAgentSecret { get; init; }

    /// <summary>
    /// The card may offer "Keep for this agent" (spec 32 §6.7): the asking agent has a sandbox and the server can store the
    /// value as one of its secret variables.
    /// </summary>
    public bool CanKeepForAgent { get; init; }

    /// <summary>One of <see cref="SecretSources"/>.</summary>
    public string Source { get; init; } = SecretSources.RequestSecret;
}

/// <summary>
/// The answer to a secret request as it is stored, signalled and shown: whether a value was provided and until when.
/// It never carries the value (spec 30 §4).
/// </summary>
public sealed record SecretResponse(
    bool Provided,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ExpiresAt = null)
{
    /// <summary>The agent the value was also kept for, as a secret variable (spec 32 §6.7).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeptForAgent { get; init; }

    /// <summary>True when the user asked to keep the value and that failed: it was provided for this conversation only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotKept { get; init; }

    public static SecretResponse Declined { get; } = new(false);
}
