using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox;

namespace Otomo.Mcp;

/// <summary>
/// Everything needed to open a connection to one MCP server (spec 13 §5.1), resolved in the caller's workspace scope:
/// the definition, the environment or headers with decrypted secrets (never logged), the OAuth options and, for stdio,
/// how to reach the agent's sandbox.
/// </summary>
public sealed record McpConnection(
    McpServer Server,
    Guid? AgentId,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, string> Headers,
    Func<CancellationToken, Task<ISandboxSession>>? Sandbox = null,
    ClientOAuthOptions? OAuth = null)
{
    /// <summary>Changes when anything that reaches the server changes (definition or secret values), so pooled sessions reconnect.</summary>
    public string Revision
    {
        get
        {
            var text = new StringBuilder()
                .Append(Server.Id).Append('|').Append(Server.Transport).Append('|').Append(Server.Command).Append('|')
                .AppendJoin('\u0001', Server.Args).Append('|').Append(Server.Url).Append('|').Append(Server.Auth).Append('|');
            foreach (var (key, value) in Env.OrderBy(e => e.Key, StringComparer.Ordinal).Concat(Headers.OrderBy(h => h.Key, StringComparer.Ordinal)))
            {
                text.Append(key).Append('=').Append(value).Append('\u0001');
            }
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
    }

    /// <summary>Never prints secret values.</summary>
    public override string ToString() => $"MCP server {Server.Name} ({Server.Transport}) for agent {AgentId}";
}

/// <summary>Resolves a server definition with its secrets in the current workspace (implemented by the server).</summary>
public interface IMcpConnectionFactory
{
    /// <summary>
    /// Throws <see cref="OtomoException"/> <c>mcp_server_not_found</c>, <c>mcp_server_disabled</c> or <c>mcp_auth_required</c>.
    /// <paramref name="sandbox"/> reaches the agent's sandbox for stdio servers.
    /// </summary>
    Task<McpConnection> CreateAsync(Guid serverId, Guid? agentId, Func<CancellationToken, Task<ISandboxSession>>? sandbox, CancellationToken ct);
}

/// <summary>What <c>Test</c> found (spec 13 §5.3): server info, the tools and warnings for tools that were skipped.</summary>
public sealed record McpDiscovery(string? ServerName, string? ServerVersion, McpToolInfo[] Tools, IReadOnlyList<string> Warnings);

/// <summary>Answers an elicitation of the server during a tool call (spec 13 §6.4).</summary>
public delegate ValueTask<ElicitResult> McpElicitationHandler(ElicitRequestParams request, CancellationToken ct);

/// <summary>
/// Pooled MCP sessions (spec 13 §6.2). Key: <c>(agentId, serverId)</c> — stdio sessions live in the agent's sandbox, and
/// HTTP sessions of agents are per agent too, so elicitations reach the right agent's user; discovery without an agent
/// uses <c>(null, serverId)</c>. Sessions close after 10 minutes idle, when the sandbox stops, or when the definition changes.
/// </summary>
public interface IMcpClientPool
{
    /// <summary>Throws <see cref="OtomoException"/> <c>mcp_unavailable</c> (502) or <c>mcp_auth_required</c> (401).</summary>
    Task<McpClientLease> AcquireAsync(McpConnection connection, CancellationToken ct);

    /// <summary>Connects (pooled) and lists the tools.</summary>
    Task<McpDiscovery> DiscoverAsync(McpConnection connection, CancellationToken ct);

    /// <summary>Closes the sessions of an agent (its sandbox stopped).</summary>
    Task CloseAgentAsync(Guid agentId);

    /// <summary>Closes the sessions of a server (it was changed or deleted).</summary>
    Task CloseServerAsync(Guid serverId);

    /// <summary>A fresh tool list a server announced with <c>tools/list_changed</c>, once.</summary>
    bool TryTakeChangedTools(Guid serverId, out McpToolInfo[] tools);
}

/// <summary>A pooled session in use; dispose it when the call is done.</summary>
public sealed class McpClientLease : IAsyncDisposable
{
    private readonly Action _release;
    private readonly Action _invalidate;
    private readonly Func<McpElicitationHandler, IDisposable> _register;
    private int _released;

    internal McpClientLease(McpClient client, Action release, Action invalidate, Func<McpElicitationHandler, IDisposable> register)
    {
        Client = client;
        _release = release;
        _invalidate = invalidate;
        _register = register;
    }

    public McpClient Client { get; }

    /// <summary>Routes the session's elicitations to <paramref name="handler"/> while the returned registration lives.</summary>
    public IDisposable HandleElicitation(McpElicitationHandler handler) => _register(handler);

    /// <summary>The session failed: the next acquire opens a new one.</summary>
    public void Invalidate() => _invalidate();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _release();
        }
        return ValueTask.CompletedTask;
    }
}

public static class McpTools
{
    /// <summary>The definition of a protocol tool as cached in <see cref="McpServer.ToolCache"/>.</summary>
    public static McpToolInfo FromProtocol(Tool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        JsonElement? annotations = tool.Annotations is null ? null : JsonSerializer.SerializeToElement(tool.Annotations, McpJson.Options);
        return new McpToolInfo(tool.Name, tool.Description, tool.InputSchema, annotations);
    }
}

internal static class McpJson
{
    public static readonly JsonSerializerOptions Options = new(ModelContextProtocol.McpJsonUtilities.DefaultOptions);
}
