using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Mcp;
using Otomo.Persistence;
using Otomo.Sandbox;

namespace Otomo.Server.Mcp;

/// <summary>
/// Resolves a server definition and decrypts its secrets for one connection (spec 13 §5.1, §8): secret env vars and headers
/// are decrypted only here, passed to that connection, and never stored in the sandbox's environment.
/// </summary>
internal sealed class McpConnectionFactory(OtomoDbContext db, ISecretStore secrets, McpOAuthService oauth) : IMcpConnectionFactory
{
    public async Task<McpConnection> CreateAsync(Guid serverId, Guid? agentId, Func<CancellationToken, Task<ISandboxSession>>? sandbox, CancellationToken ct)
    {
        var server = await db.McpServers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId, ct)
            ?? throw OtomoException.NotFound("mcp_server_not_found", "The MCP server does not exist.");
        if (!server.Enabled)
        {
            throw new OtomoException("mcp_server_disabled", $"The MCP server '{server.Name}' is turned off.", 409);
        }
        var purpose = $"MCP server {server.Name}";
        var env = new Dictionary<string, string>(server.Env, StringComparer.Ordinal);
        foreach (var (key, secretId) in server.SecretEnv)
        {
            env[key] = await secrets.RevealAsync(secretId, purpose, ct);
        }
        var headers = await HeadersAsync(server, ct);
        var options = server.Auth == McpAuth.OAuth ? await oauth.ClientOptionsAsync(server, ct) : null;
        return new McpConnection(server, agentId, env, headers, sandbox, options);
    }

    /// <summary>Plain and decrypted secret headers of an HTTP server (the bearer token as <c>Authorization: Bearer …</c>).</summary>
    public async Task<Dictionary<string, string>> HeadersAsync(McpServer server, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        var headers = new Dictionary<string, string>(server.Headers, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, secretId) in server.SecretHeaders)
        {
            var value = await secrets.RevealAsync(secretId, $"MCP server {server.Name}", ct);
            headers[key] = server.Auth == McpAuth.Bearer && key == McpServerService.BearerHeader ? "Bearer " + value : value;
        }
        return headers;
    }
}
