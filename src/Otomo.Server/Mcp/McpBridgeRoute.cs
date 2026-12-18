using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Otomo.Persistence;
using Otomo.Sandbox.Bridge;

namespace Otomo.Server.Mcp;

/// <summary>
/// otomo's MCP server for agent identities, reached from a sandbox through the host bridge (spec 09 §5.4, spec 13 §6.5).
/// Stateless Streamable HTTP: every POST runs one short-lived server over the request; the caller is the bridge identity,
/// never a user, so only agent tools are offered and each call passes the approval gate. <c>X-Otomo-Run</c> may bind the
/// call to one of the agent's active runs (approvals and questions are asked there).
/// </summary>
internal sealed class McpBridgeRoute(IServiceScopeFactory scopes, ILoggerFactory loggers) : IBridgeRoute
{
    private static readonly Dictionary<string, string[]> NoHeaders = new(StringComparer.OrdinalIgnoreCase);

    public bool Matches(string method, string path) => path == "/mcp";

    public async Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method != "POST")
        {
            // Stateless: no standalone SSE stream and no sessions to delete.
            return new BridgeResponse(405, new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["Allow"] = ["POST"] });
        }
        JsonRpcMessage? message;
        try
        {
            message = await JsonSerializer.DeserializeAsync<JsonRpcMessage>(request.Body, McpJsonUtilities.DefaultOptions, ct);
        }
        catch (JsonException)
        {
            message = null;
        }
        if (message is null)
        {
            return BridgeResponse.Error(400, "invalid_request", "The body is not a JSON-RPC message.");
        }
        var scope = scopes.CreateAsyncScope();
        try
        {
            var header = request.Headers.FirstOrDefault(h => string.Equals(h.Key, OtomoMcpServer.RunHeader, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
            var runId = await OtomoMcpServer.ResolveRunAsync(scope.ServiceProvider.GetRequiredService<OtomoDbContext>(), request.Identity, header, ct);
            var caller = new OtomoMcpCaller.Agent(request.Identity, runId);
            if (message is not JsonRpcRequest)
            {
                // Notifications and responses carry nothing to answer.
                await RunAsync(scope.ServiceProvider, caller, message, Stream.Null, ct);
                await scope.DisposeAsync();
                return new BridgeResponse(202, NoHeaders);
            }
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = ["text/event-stream"],
                ["Cache-Control"] = ["no-cache"],
            };
            return new BridgeResponse(200, headers, async (body, token) =>
            {
                await using (scope)
                {
                    await RunAsync(scope.ServiceProvider, caller, message, body, token);
                }
            });
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private async Task RunAsync(IServiceProvider services, OtomoMcpCaller caller, JsonRpcMessage message, Stream body, CancellationToken ct)
    {
        var options = new McpServerOptions();
        OtomoMcpServer.Configure(options, caller);
        var transport = new StreamableHttpServerTransport(loggers) { Stateless = true };
        await using (transport)
        {
            var server = McpServer.Create(transport, options, loggers, services);
            await using (server)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var running = server.RunAsync(stop.Token);
                try
                {
                    await transport.HandlePostRequestAsync(message, body, ct);
                }
                finally
                {
                    await stop.CancelAsync();
                    try
                    {
                        await running;
                    }
                    catch (OperationCanceledException)
                    {
                        // The server ends with the request.
                    }
                }
            }
        }
    }
}
