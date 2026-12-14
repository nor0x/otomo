using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Runtime.Artifacts;
using Otomo.Sandbox;
using Otomo.Sandbox.Bridge;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Mcp;

namespace Otomo.Server.Artifacts;

/// <summary>
/// <c>POST /bridge/v1/publish { path, title? }</c> (spec 09 §5.4, spec 14 §5.1): <c>otomo publish</c> inside a sandbox.
/// The caller is the sandbox's agent; the call passes the approval gate as <c>publish_artifact</c> and the file is read
/// through the agent's own sandbox session. <c>X-Otomo-Run</c> may bind it to one of the agent's active runs (the
/// artifact then belongs to that run's thread).
/// </summary>
internal sealed class PublishBridgeRoute(IServiceScopeFactory scopes) : IBridgeRoute
{
    private sealed record Body(string? Path, string? Title);

    public bool Matches(string method, string path) => method == "POST" && path == "/bridge/v1/publish";

    public async Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Body? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<Body>(request.Body, OtomoJson.Options, ct);
        }
        catch (JsonException)
        {
            body = null;
        }
        if (body?.Path is not { Length: > 0 } rawPath)
        {
            return BridgeResponse.Error(400, "invalid_request", "The body needs { \"path\": \"...\" }.");
        }
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            var path = ArtifactPaths.Resolve(rawPath);
            var header = request.Headers.FirstOrDefault(h => string.Equals(h.Key, OtomoMcpServer.RunHeader, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
            var runId = await OtomoMcpServer.ResolveRunAsync(services.GetRequiredService<OtomoDbContext>(), request.Identity, header, ct);
            var manager = services.GetService<ISandboxManager>() ?? throw new OtomoException("sandbox_unavailable", "This server has no sandbox provider.", 503);
            var session = await manager.GetSessionAsync(request.Identity.AgentId, ct);
            var stat = await session.StatAsync(path, ct);
            var title = string.IsNullOrWhiteSpace(body.Title) ? path[(path.LastIndexOf('/') + 1)..] : body.Title.Trim();
            var args = JsonSerializer.SerializeToElement(new
            {
                title,
                kind = Core.Outputs.OutputKinds.Name(SandboxPublishing.KindOf(path, stat.Type == FileTypes.Dir)),
                paths = new[] { path },
            });
            var parsed = ArtifactPublisher.Parse(args);
            if (await OtomoMcpServer.GateAgentCallAsync(services, new OtomoMcpCaller.Agent(request.Identity, runId), OtomoMcpServer.PublishArtifactTool, args, ct) is { } refused)
            {
                return BridgeResponse.Error(403, refused.Code, refused.Message);
            }
            var outcome = await SandboxPublishing.PublishAsync(services, request.Identity.AgentId, runId, parsed, ct);
            return BridgeResponse.Json(200, new { outcome.Result.ArtifactId, outcome.Result.VersionNumber, outcome.Result.Url, message = outcome.Summary });
        }
        catch (OtomoException ex)
        {
            return BridgeResponse.Error(ex.StatusCode, ex.ErrorCode, ex.Message);
        }
    }
}
