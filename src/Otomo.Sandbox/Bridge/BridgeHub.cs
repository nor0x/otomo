using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Otomo.Sandbox.Bridge;

/// <summary>
/// Keeps one bridge open per running sandbox (spec 09 §5.4): connects, serves, and reconnects with backoff until the
/// sandbox stops. The manager opens it after a start and closes it on stop, rebuild and delete.
/// </summary>
public sealed partial class BridgeHub(BridgeDispatcher dispatcher, TimeProvider time, ILogger<BridgeHub> log) : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private readonly ConcurrentDictionary<Guid, Loop> _loops = new();

    /// <summary>True while a bridge socket of the sandbox is connected.</summary>
    public bool IsConnected(Guid sandboxId) => _loops.TryGetValue(sandboxId, out var loop) && loop.Connected;

    /// <summary>Starts (or keeps) the bridge of a sandbox; <paramref name="session"/> gives a session for each (re)connect.</summary>
    public void Open(BridgeIdentity identity, Func<CancellationToken, Task<ISandboxSession>> session)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(session);
        _loops.GetOrAdd(identity.SandboxId, _ =>
        {
            var loop = new Loop();
            loop.Task = Task.Run(() => RunAsync(loop, identity, session), CancellationToken.None);
            return loop;
        });
    }

    public async Task CloseAsync(Guid sandboxId)
    {
        if (_loops.TryRemove(sandboxId, out var loop))
        {
            await loop.Stop.CancelAsync();
            await loop.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            loop.Stop.Dispose();
        }
    }

    private async Task RunAsync(Loop loop, BridgeIdentity identity, Func<CancellationToken, Task<ISandboxSession>> session)
    {
        var ct = loop.Stop.Token;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var s = await session(ct);
                using var socket = await s.ConnectBridgeAsync(ct);
                using var connection = new BridgeConnection(socket, identity, dispatcher, log);
                loop.Connected = true;
                failures = 0;
                LogConnected(identity.SandboxId);
                await connection.RunAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogConnectFailed(identity.SandboxId, ex.GetBaseException().Message);
            }
            finally
            {
                loop.Connected = false;
            }
            try
            {
                await Task.Delay(Backoff[Math.Min(failures++, Backoff.Length - 1)], time, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _loops.Keys.ToList())
        {
            await CloseAsync(id);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Host bridge of sandbox {SandboxId} connected.")]
    private partial void LogConnected(Guid sandboxId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Host bridge of sandbox {SandboxId} is not connected: {Error}")]
    private partial void LogConnectFailed(Guid sandboxId, string error);

    private sealed class Loop
    {
        public CancellationTokenSource Stop { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public volatile bool Connected;
    }
}
