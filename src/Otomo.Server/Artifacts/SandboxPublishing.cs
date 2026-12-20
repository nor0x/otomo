using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Artifacts;
using Otomo.Sandbox;

namespace Otomo.Server.Artifacts;

/// <summary>
/// Publishing for callers outside a native tool call (spec 14 §5.1): otomo's MCP server for external CLI agents and the
/// <c>otomo publish</c> bridge route. The caller is always an agent identity; the approval gate ran before. Files come
/// from the agent's own sandbox through its session, like the native tool.
/// </summary>
internal static class SandboxPublishing
{
    public sealed record Outcome(PublishArtifactResult Result, string Summary);

    public static async Task<Outcome> PublishAsync(IServiceProvider services, Guid agentId, Guid? runId, PublishRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);
        var db = services.GetRequiredService<OtomoDbContext>();
        var store = services.GetRequiredService<IArtifactStore>();
        var run = runId is { } id ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.AgentId == agentId, ct) : null;
        var existing = await ArtifactPublisher.FindTargetAsync(store, request, agentId, ct);
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = (await services.GetRequiredService<IRuntimeStore>().GetAgentVersionAsync(agent.CurrentVersionId, ct))?.Config;
        // A job's run publishes for the job's output type override (spec 16 §6.4).
        var jobOutputTypeId = run?.JobRunId is { } jobRunId
            ? await (from r in db.JobRuns.AsNoTracking()
                     join j in db.Jobs.AsNoTracking() on r.JobId equals j.Id
                     where r.Id == jobRunId
                     select j.OutputTypeId).FirstOrDefaultAsync(ct)
            : null;
        config = config is null ? null : Otomo.Runtime.Tasks.RunTaskDefinition.EffectiveConfig(config, jobOutputTypeId);
        Guid? outputTypeId = null;
        if (config?.OutputTypeId is { } typeId && await db.OutputTypes.AsNoTracking().AnyAsync(o => o.Id == typeId && o.Kind == request.Kind, ct))
        {
            outputTypeId = typeId;
        }
        var manager = services.GetService<ISandboxManager>();
        var prepared = await ArtifactPublisher.PrepareAsync(request, existing,
            c => manager?.GetSessionAsync(agentId, c) ?? throw new OtomoException("sandbox_unavailable", "This server has no sandbox provider.", 503),
            services.GetRequiredService<IBlobStore>(), services.GetRequiredService<IOptions<ArtifactOptions>>().Value, ct);
        var number = (existing?.LatestVersionNumber ?? 0) + 1;
        PublishArtifactResult? result = null;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        await services.GetRequiredService<DurableHarness>().CommitAsync(tx =>
            result = ArtifactPublisher.Commit(tx, prepared, new PublishContext(agentId, run?.ThreadId, run?.Id, outputTypeId), number, now,
                services.GetService<ArtifactPreviewTaskDefinition>()), ct);
        return new Outcome(result!, ArtifactPublisher.Describe(prepared, result!));
    }

    /// <summary>The kind of a file or folder published with <c>otomo publish</c>: by extension; a folder is a code project.</summary>
    public static OutputKind KindOf(string path, bool isFolder)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (isFolder)
        {
            return OutputKind.Code;
        }
        var name = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.EndsWith(".vl.json", StringComparison.Ordinal) || name.EndsWith(".vega-lite.json", StringComparison.Ordinal))
        {
            return OutputKind.Chart;
        }
        return Path.GetExtension(name) switch
        {
            ".md" or ".markdown" => OutputKind.Markdown,
            ".html" or ".htm" => OutputKind.Html,
            ".pdf" => OutputKind.Pdf,
            ".docx" => OutputKind.Docx,
            ".xlsx" => OutputKind.Xlsx,
            ".pptx" => OutputKind.Pptx,
            ".json" => OutputKind.Json,
            ".oui" => OutputKind.OpenUi,
            _ => OutputKind.Custom,
        };
    }
}
