using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Mcp;
using Otomo.Persistence;
using Otomo.Runtime.Tools.Mcp;
using Otomo.Sandbox;

namespace Otomo.Server.Mcp;

public sealed record McpServerInfoDto(string? Name, string? Version);

/// <summary>The result of <c>Test</c> (spec 13 §5.3): tools with mapped names and risk, or the error.</summary>
public sealed record McpTestResult(bool Ok, McpServerInfoDto? ServerInfo, IReadOnlyList<McpToolDto> Tools, IReadOnlyList<string> Warnings, string? Error, string? ErrorCode);

/// <summary>Discovery (spec 13 §6.1, MC-04): connects, lists the tools and stores them in <see cref="McpServer.ToolCache"/>.</summary>
public sealed class McpDiscoveryService(OtomoDbContext db, IMcpConnectionFactory connections, IMcpClientPool pool, McpServerStatus status, TimeProvider time, ISandboxManager? sandboxes = null)
{
    /// <summary>Discovery right after saving an HTTP server waits at most this long; the save never fails because of it.</summary>
    public static readonly TimeSpan SaveDiscoveryTimeout = TimeSpan.FromSeconds(10);

    public static IReadOnlyList<McpToolDto> Map(McpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return [.. server.ToolCache.Select(t => Map(server.Name, t))];
    }

    public static McpToolDto Map(string serverName, McpToolInfo tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var (risk, replay) = McpToolMapping.Classify(tool.Annotations);
        return new McpToolDto(McpToolMapping.ToolName(serverName, tool.Name), tool.Name, tool.Description, tool.InputSchema, tool.Annotations, risk.ToString(), replay.ToString());
    }

    /// <summary>Connects with <paramref name="agentId"/>'s sandbox for stdio servers; failures come back as <c>Ok = false</c>.</summary>
    public async Task<McpTestResult> TestAsync(Guid serverId, Guid? agentId, CancellationToken ct)
    {
        var server = await db.McpServers.FirstOrDefaultAsync(s => s.Id == serverId, ct)
            ?? throw OtomoException.NotFound("mcp_server_not_found", "The MCP server does not exist.");
        Func<CancellationToken, Task<ISandboxSession>>? sandbox = null;
        if (server.Transport == McpTransport.Stdio)
        {
            if (agentId is not { } agent)
            {
                throw OtomoException.Validation("agent_required", "Stdio servers run in an agent's sandbox: pick the agent to test with.");
            }
            var config = await db.Agents.AsNoTracking().Where(a => a.Id == agent)
                .Join(db.AgentVersions.AsNoTracking(), a => a.CurrentVersionId, v => v.Id, (a, v) => v.Config).FirstOrDefaultAsync(ct)
                ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
            if (!config.Sandbox.Enabled || sandboxes is null)
            {
                throw OtomoException.Validation("sandbox_required", "The agent has no sandbox to run the server in.");
            }
            sandbox = token => sandboxes.GetSessionAsync(agent, token);
        }
        try
        {
            var connection = await connections.CreateAsync(server.Id, server.Transport == McpTransport.Stdio ? agentId : null, sandbox, ct);
            var discovery = await pool.DiscoverAsync(connection, ct);
            server.ToolCache = discovery.Tools;
            server.ToolCacheUpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            status.Connected(server.Id);
            return new McpTestResult(true, new McpServerInfoDto(discovery.ServerName, discovery.ServerVersion), Map(server), discovery.Warnings, null, null);
        }
        catch (OtomoException ex) when (ex.ErrorCode is "mcp_unavailable" or "mcp_auth_required" or "mcp_server_disabled" or "sandbox_unavailable" or "sandbox_required"
            or "secret_not_found")
        {
            if (ex.ErrorCode == "mcp_auth_required")
            {
                status.NeedsReauth(server.Id);
            }
            else
            {
                status.Failed(server.Id, ex.Message);
            }
            return new McpTestResult(false, null, Map(server), [], ex.Message, ex.ErrorCode);
        }
    }

    /// <summary>After create/update of an enabled HTTP server: discover with a short timeout, never failing the save.</summary>
    public async Task DiscoverAfterSaveAsync(McpServer server, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server.Transport != McpTransport.Http || !server.Enabled || (server.Auth == McpAuth.OAuth && server.OAuthTokenSecretId is null))
        {
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SaveDiscoveryTimeout);
        try
        {
            await TestAsync(server.Id, null, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            status.Failed(server.Id, "The server did not answer in time.");
        }
    }
}
