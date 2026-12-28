using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Runtime.SessionSecrets;

namespace Otomo.Server.Sandboxes;

/// <summary>
/// Deletes the tmpfs file of a session secret that was forgotten or expired, or whose thread was deleted (spec 30 §6.4),
/// in the agent's sandbox when it is running. A stopped sandbox has an empty tmpfs; one that this server process never
/// connected to is emptied when it connects (<see cref="SandboxManager"/>).
/// </summary>
public sealed partial class SessionSecretFileCleaner(ISessionSecretStore store, SandboxManager manager, ILogger<SessionSecretFileCleaner> log)
    : BackgroundService
{
    private readonly Channel<SessionSecretInfo> _removed = Channel.CreateUnbounded<SessionSecretInfo>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Removals handled so far (for tests).</summary>
    public int Handled => Volatile.Read(ref _handled);

    private int _handled;

    private void OnChanged(object? sender, SessionSecretChange change)
    {
        if (change.Type is SessionSecretEvents.Forgotten or SessionSecretEvents.Expired)
        {
            _removed.Writer.TryWrite(change.Info);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        store.Changed += OnChanged;
        try
        {
            await foreach (var info in _removed.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    if (manager.TryGetLiveSessionOfAgent(info.AgentId) is { } session)
                    {
                        await SessionSecretFiles.DeleteAsync(session, info.ThreadId, info.Name, stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is OtomoException or HttpRequestException or IOException)
                {
                    LogDeleteFailed(info.Name, info.AgentId, ex.Message);
                }
                Interlocked.Increment(ref _handled);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            store.Changed -= OnChanged;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the file of session secret {Name} in the sandbox of agent {AgentId}: {Error}")]
    private partial void LogDeleteFailed(string name, Guid agentId, string error);
}
