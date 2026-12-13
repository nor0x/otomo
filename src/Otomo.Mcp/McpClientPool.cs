using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Core;

namespace Otomo.Mcp;

/// <summary>The <see cref="IMcpClientPool"/> of spec 13 §6.2 (MC-05).</summary>
public sealed partial class McpClientPool : IMcpClientPool, IAsyncDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(Guid? AgentId, Guid ServerId), Session> _sessions = new();
    private readonly ConcurrentDictionary<Guid, McpToolInfo[]> _changedTools = new();
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly HttpClient _http;
    private readonly ITimer _sweeper;
    private readonly McpServerStatus _status;

    public McpClientPool(TimeProvider time, McpServerStatus? status = null, ILoggerFactory? loggers = null, HttpMessageHandler? httpHandler = null)
    {
        _status = status ?? new McpServerStatus();
        _time = time;
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _log = _loggers.CreateLogger<McpClientPool>();
        _http = new HttpClient(httpHandler ?? new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2) }, disposeHandler: httpHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _sweeper = time.CreateTimer(_ => _ = SweepAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Open sessions (for tests and diagnostics).</summary>
    public int OpenSessions => _sessions.Values.Count(s => s.Client is not null);

    public async Task<McpClientLease> AcquireAsync(McpConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var key = (connection.AgentId, connection.Server.Id);
        var revision = connection.Revision;
        while (true)
        {
            var session = _sessions.GetOrAdd(key, _ => new Session(this, key));
            await session.Lock.WaitAsync(ct);
            try
            {
                if (session.Closed)
                {
                    continue;
                }
                if (session.Client is { } existing && (session.Broken || session.Revision != revision || existing.Completion.IsCompleted))
                {
                    await session.DisconnectAsync();
                }
                if (session.Client is null)
                {
                    await session.ConnectAsync(connection, revision, ct);
                }
                session.Leases++;
                session.LastUsed = _time.GetUtcNow();
                return new McpClientLease(session.Client!, session.Release, session.Invalidate, session.Register);
            }
            finally
            {
                session.Lock.Release();
            }
        }
    }

    public async Task<McpDiscovery> DiscoverAsync(McpConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        for (var attempt = 0; ; attempt++)
        {
            var lease = await AcquireAsync(connection, ct);
            await using (lease)
            {
                try
                {
                    var tools = await lease.Client.ListToolsAsync(cancellationToken: ct);
                    var info = lease.Client.ServerInfo;
                    var (valid, warnings) = Validate(tools.Select(t => t.ProtocolTool));
                    return new McpDiscovery(info?.Name, info?.Version, valid, warnings);
                }
                catch (Exception ex) when (IsConnectionFailure(ex) && !ct.IsCancellationRequested)
                {
                    lease.Invalidate();
                    if (attempt > 0)
                    {
                        throw Unavailable(connection, ex);
                    }
                }
            }
        }
    }

    /// <summary>Tools whose input schema is not a JSON object schema are skipped with a warning (spec 13 §5.2).</summary>
    public static (McpToolInfo[] Tools, IReadOnlyList<string> Warnings) Validate(IEnumerable<Tool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var valid = new List<McpToolInfo>();
        var warnings = new List<string>();
        foreach (var tool in tools)
        {
            var schema = tool.InputSchema;
            if (schema.ValueKind != System.Text.Json.JsonValueKind.Object
                || !schema.TryGetProperty("type", out var type) || type.ValueKind != System.Text.Json.JsonValueKind.String || type.GetString() != "object")
            {
                warnings.Add($"Tool '{tool.Name}' was skipped: its input schema is not a JSON object schema.");
                continue;
            }
            valid.Add(McpTools.FromProtocol(tool));
        }
        return ([.. valid], warnings);
    }

    public async Task CloseAgentAsync(Guid agentId)
    {
        foreach (var key in _sessions.Keys.Where(k => k.AgentId == agentId).ToList())
        {
            await CloseAsync(key);
        }
    }

    public async Task CloseServerAsync(Guid serverId)
    {
        foreach (var key in _sessions.Keys.Where(k => k.ServerId == serverId).ToList())
        {
            await CloseAsync(key);
        }
        _changedTools.TryRemove(serverId, out _);
    }

    public bool TryTakeChangedTools(Guid serverId, out McpToolInfo[] tools) => _changedTools.TryRemove(serverId, out tools!);

    /// <summary>The server refused the credentials (401/403, or a sign-in that is needed), anywhere in the exception chain.</summary>
    public static bool IsAuthFailure(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OtomoException { ErrorCode: "mcp_auth_required" } or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                return true;
            }
            if (e is AggregateException aggregate && aggregate.InnerExceptions.Any(IsAuthFailure))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Failures of the connection itself (worth one retry), as opposed to errors the server answered with.</summary>
    public static bool IsConnectionFailure(Exception ex) => !IsAuthFailure(ex) && ex switch
    {
        McpProtocolException => false,
        OtomoException { ErrorCode: "mcp_auth_required" } => false,
        ClientTransportClosedException or IOException or HttpRequestException or System.Net.WebSockets.WebSocketException
            or ObjectDisposedException or TimeoutException or OtomoException { ErrorCode: "mcp_unavailable" } => true,
        McpException e when e.InnerException is not null => IsConnectionFailure(e.InnerException),
        McpException => true,
        InvalidOperationException => true,
        _ => false,
    };

    public static OtomoException Unavailable(McpConnection connection, Exception ex)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is OtomoException { ErrorCode: "mcp_unavailable" or "mcp_auth_required" } known)
        {
            return known;
        }
        return new OtomoException("mcp_unavailable", $"The MCP server '{connection.Server.Name}' is not reachable: {Describe(ex)}", 502);
    }

    private static string Describe(Exception ex)
    {
        var message = ex.InnerException is { } inner && ex is McpException or ClientTransportClosedException ? $"{ex.Message} ({inner.Message})" : ex.Message;
        return message.Length > 300 ? message[..300] + "…" : message;
    }

    private static bool IsUnauthorized(Exception ex) =>
        IsAuthFailure(ex) || ex.Message.Contains("401", StringComparison.Ordinal) && ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase);

    private async Task CloseAsync((Guid?, Guid) key)
    {
        if (!_sessions.TryRemove(key, out var session))
        {
            return;
        }
        await session.Lock.WaitAsync();
        try
        {
            session.Closed = true;
            await session.DisconnectAsync();
        }
        finally
        {
            session.Lock.Release();
        }
    }

    private async Task SweepAsync()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, session) in _sessions)
        {
            if (session.Client is not null && session.Leases == 0 && now - session.LastUsed >= IdleTimeout)
            {
                LogIdleClose(_log, key.ServerId, key.AgentId);
                await CloseAsync(key);
            }
        }
    }

    /// <summary>Runs the idle sweep now (tests advance a fake clock and call this).</summary>
    public Task SweepNowAsync() => SweepAsync();

    public async ValueTask DisposeAsync()
    {
        await _sweeper.DisposeAsync();
        foreach (var key in _sessions.Keys.ToList())
        {
            await CloseAsync(key);
        }
        _http.Dispose();
    }

    private sealed class Session(McpClientPool pool, (Guid? AgentId, Guid ServerId) key)
    {
        private readonly List<McpElicitationHandler> _handlers = [];

        public SemaphoreSlim Lock { get; } = new(1, 1);
        public McpClient? Client { get; private set; }
        public string? Revision { get; private set; }
        public bool Broken { get; private set; }
        public bool Closed { get; set; }
        public int Leases { get; set; }
        public DateTimeOffset LastUsed { get; set; }

        public async Task ConnectAsync(McpConnection connection, string revision, CancellationToken ct)
        {
            var server = connection.Server;
            IClientTransport transport;
            if (server.Transport == Core.McpTransport.Stdio)
            {
                if (connection.Sandbox is null || connection.AgentId is null)
                {
                    throw new OtomoException("sandbox_required", $"The MCP server '{server.Name}' runs in an agent's sandbox: pick an agent.", 400);
                }
                var session = await connection.Sandbox(ct);
                var spec = new Sandbox.StdioSpec(server.Command!, server.Args, connection.Env);
                transport = new SandboxStdioClientTransport(session, spec, server.Name, pool._loggers);
            }
            else
            {
                var headers = new Dictionary<string, string>(connection.Headers);
                transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(server.Url!),
                    Name = server.Name,
                    AdditionalHeaders = headers,
                    OAuth = connection.OAuth,
                    TransportMode = HttpTransportMode.AutoDetect,
                    ConnectionTimeout = ConnectTimeout,
                }, pool._http, pool._loggers, ownsHttpClient: false);
            }

            var options = new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "otomo", Version = typeof(McpClientPool).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" },
                InitializationTimeout = ConnectTimeout,
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = ElicitAsync,
                    NotificationHandlers =
                    [
                        new(NotificationMethods.ToolListChangedNotification, (_, _) =>
                        {
                            _ = RefreshToolsAsync();
                            return ValueTask.CompletedTask;
                        }),
                    ],
                },
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                Client = await McpClient.CreateAsync(transport, options, pool._loggers, timeout.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsUnauthorized(ex))
            {
                pool._status.NeedsReauth(server.Id);
                throw new OtomoException("mcp_auth_required", $"The MCP server '{server.Name}' needs you to sign in again.", 401);
            }
            catch (OtomoException ex) when (ex.ErrorCode is "sandbox_required" or "sandbox_unavailable")
            {
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException || timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                var error = Unavailable(connection, ex);
                pool._status.Failed(server.Id, error.Message);
                throw error;
            }
            pool._status.Connected(server.Id);
            Revision = revision;
            Broken = false;
            LogConnected(pool._log, server.Name, key.AgentId);
        }

        public async Task DisconnectAsync()
        {
            if (Client is { } client)
            {
                Client = null;
                try
                {
                    await client.DisposeAsync();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or McpException or HttpRequestException
                    or System.Net.WebSockets.WebSocketException or InvalidOperationException)
                {
                    // Already gone.
                }
            }
            Broken = false;
            Revision = null;
        }

        public void Release()
        {
            lock (_handlers)
            {
                Leases = Math.Max(0, Leases - 1);
            }
            LastUsed = pool._time.GetUtcNow();
        }

        public void Invalidate() => Broken = true;

        public Registration Register(McpElicitationHandler handler)
        {
            lock (_handlers)
            {
                _handlers.Add(handler);
            }
            return new Registration(() =>
            {
                lock (_handlers)
                {
                    _handlers.Remove(handler);
                }
            });
        }

        /// <summary>Goes to the oldest call that is waiting on this session; with none, the elicitation is declined.</summary>
        private ValueTask<ElicitResult> ElicitAsync(ElicitRequestParams? request, CancellationToken ct)
        {
            McpElicitationHandler? handler;
            lock (_handlers)
            {
                handler = _handlers.FirstOrDefault();
            }
            return handler is null || request is null ? ValueTask.FromResult(new ElicitResult { Action = "decline" }) : handler(request, ct);
        }

        private async Task RefreshToolsAsync()
        {
            try
            {
                if (Client is { } client)
                {
                    var tools = await client.ListToolsAsync();
                    pool._changedTools[key.ServerId] = Validate(tools.Select(t => t.ProtocolTool)).Tools;
                }
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is McpProtocolException)
            {
                LogRefreshFailed(pool._log, key.ServerId, ex.Message);
            }
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                dispose();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to MCP server {Server} for agent {AgentId}")]
    private static partial void LogConnected(ILogger logger, string server, Guid? agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closed idle MCP session of server {ServerId} for agent {AgentId}")]
    private static partial void LogIdleClose(ILogger logger, Guid serverId, Guid? agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh the tools of MCP server {ServerId}: {Error}")]
    private static partial void LogRefreshFailed(ILogger logger, Guid serverId, string error);
}
