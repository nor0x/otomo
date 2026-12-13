using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Sandbox;

namespace Otomo.Mcp;

/// <summary>
/// The stdio transport of spec 13 §5.1 (MC-02): the MCP server runs inside the agent's sandbox through sandboxd's
/// <c>GET /v1/stdio</c>; its stdin/stdout travel as binary WebSocket frames and are handed to the SDK's stream transport.
/// The host never runs the command itself (D12).
/// </summary>
public sealed class SandboxStdioClientTransport(ISandboxSession session, StdioSpec spec, string name, ILoggerFactory? loggers = null) : IClientTransport
{
    public string Name { get; } = name;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        var socket = await session.ConnectStdioAsync(spec, cancellationToken);
        try
        {
            var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true);
            return await new StreamClientTransport(stream, stream, loggers).ConnectAsync(cancellationToken);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
