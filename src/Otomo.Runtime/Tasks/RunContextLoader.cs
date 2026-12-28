using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Runtime.Context;
using Otomo.Runtime.Tools;

namespace Otomo.Runtime.Tasks;

/// <summary>Loads what a run's model call is built from (scoped).</summary>
public sealed class RunContextLoader(
    IRuntimeStore store,
    IDurableStorage storage,
    IToolRegistry registry,
    IModelCatalog catalog,
    IRuntimeEnvironment environment,
    SessionSecrets.ISessionSecretStore? secrets = null,
    SessionSecrets.IAgentSecretEnv? agentSecrets = null)
{
    private const int PageSize = 500;

    public async Task<RunContext> LoadAsync(RunState run, AgentVersion version, Agent agent, ModelRef model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(agent);
        var config = RunTaskDefinition.EffectiveConfig(version.Config, run.OutputTypeId);
        var (entries, compaction) = await ReadHistoryAsync(run.ThreadId, ct);
        var queue = await ReadDocAsync<QueueDoc>(run.ThreadId, ThreadDocs.Queue, ct);
        var plan = await ReadDocAsync<PlanDoc>(run.ThreadId, ThreadDocs.Plan, ct);
        var output = config.OutputTypeId is { } outputTypeId ? await store.GetOutputTypeAsync(outputTypeId, ct) : null;
        var skillIds = Outputs.EffectiveSkills.IdsOf(config, output);
        return new RunContext
        {
            RunId = run.RunId,
            ThreadId = run.ThreadId,
            Agent = agent,
            Config = config,
            Workspace = await store.GetWorkspaceAsync(ct),
            UserName = run.UserId is null ? null : await store.GetUserNameAsync(run.UserId, ct),
            Model = await catalog.GetAsync(model, ct),
            Tools = await registry.ResolveAsync(agent.Id, config, ct),
            Entries = entries,
            Compaction = compaction,
            Plan = plan,
            ExcludedEntryIds = queue is null ? new HashSet<Guid>() : queue.Items.Select(i => i.EntryId).ToHashSet(),
            KnowledgeBases = config.Knowledge.KnowledgeBaseIds.Length == 0 ? [] : await store.GetKnowledgeBasesAsync(config.Knowledge.KnowledgeBaseIds, ct),
            Skills = skillIds.Length == 0 ? [] : await store.GetSkillsAsync(skillIds, ct),
            OutputType = output,
            SandboxAvailable = config.Sandbox.Enabled && environment.SandboxAvailable,
            SessionSecrets = secrets?.List(run.ThreadId, agent.Id) ?? [],
            AgentSecrets = agentSecrets is null ? [] : await agentSecrets.ListAsync(agent.Id, ct),
            StartSeq = run.StartSeq ?? long.MaxValue,
            Guests = (await store.GetAgentsAsync(GuestIds(entries), ct)).ToDictionary(a => a.Id),
            Colleagues = config.Colleagues.Enabled ? await store.GetColleaguesAsync(agent.Id, ContextBuilder.MaxColleagues, ct) : [],
        };
    }

    private static List<Guid> GuestIds(List<EntryRecord> entries) => [.. entries
        .Where(e => e.Type == EntryTypes.GuestMessage)
        .Select(e => EntryJson.Read<GuestMessagePayload>(e.Payload)?.GuestAgentId)
        .OfType<Guid>()
        .Distinct()];

    /// <summary>The sealed entries after the latest compaction, and that compaction.</summary>
    public async Task<(List<EntryRecord> Entries, CompactionPayload? Compaction)> ReadHistoryAsync(Guid threadId, CancellationToken ct)
    {
        var doc = await ReadDocAsync<CompactionDoc>(threadId, ThreadDocs.Compaction, ct);
        var entries = await ReadEntriesAsync(storage, threadId, doc?.ReplacesThroughSeq ?? 0, ct);
        CompactionPayload? compaction = null;
        if (doc is not null && entries.FirstOrDefault(e => e.Id == doc.EntryId) is { } entry)
        {
            compaction = EntryJson.Read<CompactionPayload>(entry.Payload);
        }
        return ([.. entries.Where(e => e.State == EntryState.Sealed)], compaction);
    }

    public static async Task<List<EntryRecord>> ReadEntriesAsync(IDurableStorage storage, Guid threadId, long afterSeq, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var all = new List<EntryRecord>();
        while (true)
        {
            var page = await storage.ReadEntriesAsync(threadId, afterSeq, PageSize, ct);
            all.AddRange(page);
            if (page.Count < PageSize)
            {
                return all;
            }
            afterSeq = page[^1].Seq;
        }
    }

    private async Task<T?> ReadDocAsync<T>(Guid scope, string name, CancellationToken ct) where T : class
    {
        var doc = await storage.GetStateDocAsync(scope, name, ct);
        return doc is null ? null : EntryJson.Read<T>(doc.Value);
    }
}
