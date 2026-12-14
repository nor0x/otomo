using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Runtime.Context;

namespace Otomo.Runtime.Knowledge;

/// <summary>
/// Auto-retrieval (spec 11 §6.3): before a model call of an agent with <c>Knowledge.AutoRetrieve</c>, search its knowledge
/// bases with the latest user message. The result is memoized per run step, so a rerun builds the same context. A failing
/// search never fails the run: the step goes on without knowledge.
/// </summary>
public static class KnowledgeAutoRetrieval
{
    public const int MaxQueryChars = 2_000;

    public static async Task<RunContext> ApplyAsync<TState>(TaskContext<TState> ctx, RunContext run, int stepIndex, ILogger log, CancellationToken ct)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(log);
        var settings = run.Config.Knowledge;
        if (!settings.AutoRetrieve || run.KnowledgeBases.Count == 0 || LatestUserText(run) is not { } query)
        {
            return run;
        }
        var service = ctx.Services.GetService<IKnowledgeService>();
        if (service is null)
        {
            return run;
        }
        var ids = run.KnowledgeBases.Select(k => k.Id).ToList();
        var topK = Math.Clamp(settings.AutoRetrieveTopK, 1, 20);
        var result = await ctx.MemoAsync($"knowledge:{stepIndex}", async c =>
        {
            try
            {
                return await service.SearchAsync(new KnowledgeQuery(query, ids, topK), c);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Auto-retrieval for run {RunId} failed ({Error}); the step continues without knowledge", run.RunId, ex.GetType().Name);
                return KnowledgeSearchResult.Empty;
            }
        }, ct);
        return result.Hits.Count == 0 && result.Entities.Count == 0 ? run : run with { RetrievedKnowledge = result };
    }

    /// <summary>The text of the latest user message the model will see, cut to <see cref="MaxQueryChars"/>.</summary>
    public static string? LatestUserText(RunContext run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var entry = run.Entries
            .Where(e => e.Type == EntryTypes.UserMessage && !run.ExcludedEntryIds.Contains(e.Id))
            .OrderBy(e => e.Seq)
            .LastOrDefault();
        var text = entry is null ? null : EntryJson.Read<UserMessagePayload>(entry.Payload)?.Text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > MaxQueryChars ? text[..MaxQueryChars] : text;
    }
}
