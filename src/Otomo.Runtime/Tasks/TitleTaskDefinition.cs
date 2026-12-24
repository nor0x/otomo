using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Providers.Pipeline;
using Otomo.Runtime.Context;
using Otomo.Runtime.Projections;

namespace Otomo.Runtime.Tasks;

public sealed class TitleState
{
    public Guid ThreadId { get; set; }
    public Guid AgentId { get; set; }
}

/// <summary>
/// <c>otomo.title</c> (spec 06 §6.3): names a thread from its first user message and first answer, with the workspace
/// small task model, else its default model, else the agent's. Without a model, when the call fails or when the model
/// answers with nothing, the start of the first user message is the title, so a thread never stays untitled.
/// </summary>
public sealed class TitleTaskDefinition(ILogger<TitleTaskDefinition> log) : TaskDefinition<TitleState>
{
    public const string KindName = "otomo.title";
    public const int MaxTitleLength = 200;
    /// <summary>The longest fallback title, before its ellipsis.</summary>
    public const int MaxFallbackLength = 60;
    /// <summary>
    /// Room for the reasoning of reasoning models: they spend output tokens on it before the title, and a small budget
    /// ends with nothing (#59). <see cref="Clean"/> keeps the first line.
    /// </summary>
    public const int MaxOutputTokens = 200;
    private const int MaxInputChars = 4000;

    /// <summary>Warns once per process that titles come from the first message (no model to write them).</summary>
    private static int warnedNoModel;

    public override string Name => KindName;

    public override string InitialPhase => "title";

    public override IReadOnlyDictionary<string, PhaseHandler<TitleState>> Phases => field ??= RuntimeLogScope.Wrap(new Dictionary<string, PhaseHandler<TitleState>>
    {
        ["title"] = TitleAsync,
    }, log, s => new() { [RuntimeLogScope.AgentId] = s.AgentId, [RuntimeLogScope.ThreadId] = s.ThreadId });

    private async Task<PhaseOutcome<TitleState>> TitleAsync(TaskContext<TitleState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var entries = await storage.ReadEntriesAsync(s.ThreadId, 0, 50, ct);
        var user = entries.FirstOrDefault(e => e.Type == EntryTypes.UserMessage) is { } u ? EntryJson.Read<UserMessagePayload>(u.Payload)?.Text : null;
        if (string.IsNullOrWhiteSpace(user))
        {
            return PhaseOutcome<TitleState>.Complete(s);
        }
        string? title = null;
        try
        {
            title = await ctx.MemoAsync("title", c => GenerateAsync(ctx, entries, user, c), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not DurableCrashException and not DurableCommitException)
        {
            log.LogWarning(ex, "The title model failed for thread {ThreadId}; the first message names it", s.ThreadId);
        }
        // Deterministic from the stored message, so a rerun names the thread the same way.
        title ??= FallbackTitle(user);
        if (!string.IsNullOrWhiteSpace(title))
        {
            var store = ctx.Services.GetRequiredService<IRuntimeStore>();
            if (await store.GetThreadAsync(s.ThreadId, ct) is { } thread && string.IsNullOrEmpty(thread.Title))
            {
                ctx.Tx.Project(new ThreadTitleGenerated(s.ThreadId, title));
                ThreadEvents.EmitThreadUpdated(ctx.Tx, thread, title);
            }
        }
        return PhaseOutcome<TitleState>.Complete(s);
    }

    /// <summary>The model's title, or null without a model or when it answers with nothing.</summary>
    private async Task<string?> GenerateAsync(TaskContext<TitleState> ctx, IReadOnlyList<EntryRecord> entries, string user, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var answer = entries.FirstOrDefault(e => e.Type == EntryTypes.AssistantMessage && e.State == EntryState.Sealed && HasText(e)) is { } a
            ? EntryJson.Read<AssistantMessagePayload>(a.Payload)?.Text
            : null;
        var workspace = await store.GetWorkspaceAsync(ct);
        var model = workspace?.Settings.SmallTaskModel ?? workspace?.Settings.DefaultModel;
        if (model is null && await store.GetAgentAsync(s.AgentId, ct) is { } agent
            && await store.GetAgentVersionAsync(agent.CurrentVersionId, ct) is { } version)
        {
            model = version.Config.Model.Primary;
        }
        if (model is null)
        {
            if (Interlocked.Exchange(ref warnedNoModel, 1) == 0)
            {
                log.LogWarning("No model writes thread titles (no small task model, default model or agent model); threads are named after their first message. Set a small task model in the workspace settings for better titles.");
            }
            return null;
        }
        var factory = ctx.Services.GetRequiredService<IModelClientFactory>();
        var client = await factory.GetChatClientAsync(model, new ModelCallContext(ModelPurpose.Title, s.AgentId), ct);
        var conversation = $"User: {Cut(user)}\n\nAssistant: {Cut(answer ?? "")}";
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, PromptTexts.Title), new ChatMessage(ChatRole.User, conversation)],
            // Low effort: a title needs no thinking. ReasoningGuardChatClient drops it for models without reasoning.
            new ChatOptions { MaxOutputTokens = MaxOutputTokens, Reasoning = ReasoningMapping.ToReasoningOptions(Core.ReasoningEffort.Low) },
            ct);
        var title = Clean(response.Text);
        if (title is null)
        {
            log.LogWarning("The title model {ModelId} answered without a title for thread {ThreadId} (finish reason {FinishReason}); the first message names it",
                model.ModelId, s.ThreadId, response.FinishReason);
        }
        return title;
    }

    private static bool HasText(EntryRecord entry) => !string.IsNullOrWhiteSpace(EntryJson.Read<AssistantMessagePayload>(entry.Payload)?.Text);

    private static string Cut(string text) => text.Length <= MaxInputChars ? text : text[..MaxInputChars];

    /// <summary>
    /// The title when no model writes one: the first message with its whitespace collapsed, cut at a word boundary to at
    /// most <see cref="MaxFallbackLength"/> characters, with an ellipsis when cut.
    /// </summary>
    public static string? FallbackTitle(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        var text = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= MaxFallbackLength)
        {
            return text;
        }
        var cut = text[..(MaxFallbackLength + 1)];
        var space = cut.LastIndexOf(' ');
        // A single long word (a URL, a path) is cut in it.
        var head = space > 0 ? cut[..space] : text[..MaxFallbackLength];
        return head.TrimEnd(' ', '.', ',', ';', ':', '-') + "…";
    }

    /// <summary>The first line without quotes, markdown markers and a trailing period.</summary>
    public static string? Clean(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }
        var line = title.Trim().Split('\n')[0].Trim().Trim('"', '\'', '“', '”', '*', '#', ' ').TrimEnd('.', ' ');
        if (line.Length > MaxTitleLength)
        {
            line = line[..MaxTitleLength];
        }
        return line.Length == 0 ? null : line;
    }
}
