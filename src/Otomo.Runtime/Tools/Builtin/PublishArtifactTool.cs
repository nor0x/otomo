using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Runtime.Artifacts;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>
/// <c>publish_artifact</c> (spec 14 §5.1): stores sandbox files or inline content as an artifact version. Idempotent per
/// tool call: the stored files and the artifact and version IDs are memoized, and the version is committed together with
/// the tool result, so a rerun never creates a duplicate. Published files are data (D16): publishing changes no approval,
/// tool or block list.
/// </summary>
public sealed class PublishArtifactTool : IAgentTool
{
    public const string Name = BuiltinTools.PublishArtifact;

    public ToolDescriptor Descriptor { get; } = new(
        Name,
        "Publish a deliverable as an artifact the user can open, download and keep: sandbox files or folders (paths), or text "
            + "(content). Publishing again with the returned artifactId adds a new version.",
        BuiltinTools.Schema(ArtifactPublisher.Schema),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None);

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var services = invocation.Host.Services;
        if (services.GetService<IArtifactStore>() is not { } artifacts)
        {
            return ToolResult.Error("artifacts_unavailable", "This server cannot store artifacts.");
        }
        try
        {
            var request = ArtifactPublisher.Parse(invocation.Arguments);
            var existing = await ArtifactPublisher.FindTargetAsync(artifacts, request, invocation.AgentId, ct);
            var options = services.GetRequiredService<IOptions<ArtifactOptions>>().Value;
            var blobs = services.GetRequiredService<IBlobStore>();
            var prepared = await invocation.Host.MemoAsync("publish",
                c => ArtifactPublisher.PrepareAsync(request, existing, invocation.Host.GetSandboxAsync, blobs, options, c), ct);
            var outputTypeId = await OutputTypeIdAsync(services, invocation, request, ct);
            var number = (existing?.LatestVersionNumber ?? 0) + 1;
            var result = ArtifactPublisher.Commit(invocation.Host.Tx, prepared,
                new PublishContext(invocation.AgentId, invocation.ThreadId, invocation.RunId, outputTypeId), number, invocation.Host.Time.GetUtcNow(),
                services.GetService<ArtifactPreviewTaskDefinition>());
            return new ToolResult(ToolResultStatus.Ok, [ToolContent.FromText(ArtifactPublisher.Describe(prepared, result)), ToolContent.FromJson(
                System.Text.Json.JsonSerializer.SerializeToElement(result, OtomoJson.Options))]);
        }
        catch (OtomoException ex)
        {
            return ToolResult.Error(ex.ErrorCode, ex.Message);
        }
    }

    /// <summary>The agent's output type, when the artifact is of its kind.</summary>
    private static async Task<Guid?> OutputTypeIdAsync(IServiceProvider services, ToolInvocation invocation, PublishRequest request, CancellationToken ct)
    {
        if (invocation.Config.OutputTypeId is not { } id)
        {
            return null;
        }
        var output = await services.GetRequiredService<IRuntimeStore>().GetOutputTypeAsync(id, ct);
        return output?.Kind == request.Kind ? id : null;
    }
}
