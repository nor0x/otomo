using System.Text.Json;

namespace Otomo.Sandbox.Bridge;

/// <summary>
/// Who calls through the bridge: an agent via its sandbox, never a user (spec 09 §5.4). Bridge routes act with exactly
/// this identity, so a process in the sandbox can do only what the agent may do.
/// </summary>
public sealed record BridgeIdentity(Guid WorkspaceId, Guid AgentId, Guid SandboxId);

/// <summary>A request that arrived over the bridge. <c>Path</c> has no query; <c>Query</c> starts with <c>?</c> or is empty.</summary>
public sealed record BridgeRequest(
    string Method,
    string Path,
    string Query,
    IReadOnlyDictionary<string, string[]> Headers,
    Stream Body,
    BridgeIdentity Identity);

/// <summary>A response; <c>WriteBodyAsync</c> streams the body (null: none).</summary>
public sealed record BridgeResponse(int Status, IReadOnlyDictionary<string, string[]> Headers, Func<Stream, CancellationToken, Task>? WriteBodyAsync = null)
{
    public static BridgeResponse Json<T>(int status, T value) where T : notnull
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Otomo.Core.OtomoJson.Options);
        return new BridgeResponse(status, new Dictionary<string, string[]> { ["Content-Type"] = ["application/json"] }, (s, ct) => s.WriteAsync(bytes, ct).AsTask());
    }

    public static BridgeResponse Error(int status, string errorCode, string message) =>
        Json(status, new BridgeError(errorCode, message));
}

public sealed record BridgeError(string ErrorCode, string Message);

/// <summary>One allowlisted route of the bridge (spec 13 adds <c>/mcp</c>, spec 14 <c>publish</c>, spec 15 <c>ask</c>).</summary>
public interface IBridgeRoute
{
    bool Matches(string method, string path);

    Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct);
}

/// <summary>
/// Dispatches bridge requests: only <c>/mcp</c> and <c>/bridge/v1/*</c> are reachable, everything else (the whole
/// <c>/api</c>) is <c>404</c> without touching the server's API pipeline.
/// </summary>
public sealed class BridgeDispatcher(IEnumerable<IBridgeRoute> routes)
{
    private readonly IBridgeRoute[] _routes = [.. routes];

    public static bool IsAllowed(string path) =>
        path == "/mcp" || path.StartsWith("/mcp/", StringComparison.Ordinal) || path.StartsWith("/bridge/v1/", StringComparison.Ordinal);

    public async Task<BridgeResponse> DispatchAsync(BridgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Normalized paths only: no dot segments or encoded slashes that could sneak past the prefix check.
        if (!IsAllowed(request.Path) || request.Path.Contains("/../", StringComparison.Ordinal) || request.Path.Contains("%2f", StringComparison.OrdinalIgnoreCase))
        {
            return BridgeResponse.Error(404, "not_found", "Not found.");
        }
        var route = _routes.FirstOrDefault(r => r.Matches(request.Method, request.Path));
        return route is null
            ? BridgeResponse.Error(404, "not_found", "Not found.")
            : await route.HandleAsync(request, ct);
    }
}

/// <summary><c>GET /bridge/v1/ping</c> → <c>{ agentId, sandboxId }</c>: lets <c>otomo ping</c> check the bridge.</summary>
public sealed class PingBridgeRoute : IBridgeRoute
{
    public bool Matches(string method, string path) => method == "GET" && path == "/bridge/v1/ping";

    public Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(BridgeResponse.Json(200, new { agentId = request.Identity.AgentId, sandboxId = request.Identity.SandboxId }));
    }
}
