using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers;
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
/// small task model, else its default model, else the agent's. Failures are ignored; the thread keeps no title.
/// </summary>
public sealed class TitleTaskDefinition(ILogger<TitleTaskDefinition> log) : TaskDefinition<TitleState>
{
    public const string KindName = "otomo.title";
    public const int MaxTitleLength = 200;
    private const int MaxInputChars = 4000;

    public override string Name => KindName;

    public override string InitialPhase => "title";

    public override IReadOnlyDictionary<string, PhaseHandler<TitleState>> Phases => field ??= RuntimeLogScope.Wrap(new Dictionary<string, PhaseHandler<TitleState>>
    {
        ["title"] = TitleAsync,
    }, log, s => new() { [RuntimeLogScope.AgentId] = s.AgentId, [RuntimeLogScope.ThreadId] = s.ThreadId });

    private async Task<PhaseOutcome<TitleState>> TitleAsync(TaskContext<TitleState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        try
        {
            var title = await ctx.MemoAsync("title", c => GenerateAsync(ctx, c), ct);
            if (!string.IsNullOrWhiteSpace(title))
            {
                var store = ctx.Services.GetRequiredService<IRuntimeStore>();
                if (await store.GetThreadAsync(s.ThreadId, ct) is { } thread && string.IsNullOrEmpty(thread.Title))
                {
                    ctx.Tx.Project(new ThreadTitleGenerated(s.ThreadId, title));
                    ThreadEvents.EmitThreadUpdated(ctx.Tx, thread, title);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not DurableCrashException and not DurableCommitException)
        {
            log.LogInformation(ex, "No title for thread {ThreadId}", s.ThreadId);
        }
        return PhaseOutcome<TitleState>.Complete(s);
    }

    private static async Task<string?> GenerateAsync(TaskContext<TitleState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var entries = await storage.ReadEntriesAsync(s.ThreadId, 0, 50, ct);
        var user = entries.FirstOrDefault(e => e.Type == EntryTypes.UserMessage) is { } u ? EntryJson.Read<UserMessagePayload>(u.Payload)?.Text : null;
        var answer = entries.FirstOrDefault(e => e.Type == EntryTypes.AssistantMessage && e.State == EntryState.Sealed && HasText(e)) is { } a
            ? EntryJson.Read<AssistantMessagePayload>(a.Payload)?.Text
            : null;
        if (string.IsNullOrWhiteSpace(user))
        {
            return null;
        }
        var workspace = await store.GetWorkspaceAsync(ct);
        var model = workspace?.Settings.SmallTaskModel ?? workspace?.Settings.DefaultModel;
        if (model is null && await store.GetAgentAsync(s.AgentId, ct) is { } agent
            && await store.GetAgentVersionAsync(agent.CurrentVersionId, ct) is { } version)
        {
            model = version.Config.Model.Primary;
        }
        if (model is null)
        {
            return null;
        }
        var factory = ctx.Services.GetRequiredService<IModelClientFactory>();
        var client = await factory.GetChatClientAsync(model, new ModelCallContext(ModelPurpose.Title, s.AgentId), ct);
        var conversation = $"User: {Cut(user)}\n\nAssistant: {Cut(answer ?? "")}";
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, PromptTexts.Title), new ChatMessage(ChatRole.User, conversation)],
            new ChatOptions { MaxOutputTokens = 30 },
            ct);
        return Clean(response.Text);
    }

    private static bool HasText(EntryRecord entry) => !string.IsNullOrWhiteSpace(EntryJson.Read<AssistantMessagePayload>(entry.Payload)?.Text);

    private static string Cut(string text) => text.Length <= MaxInputChars ? text : text[..MaxInputChars];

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
