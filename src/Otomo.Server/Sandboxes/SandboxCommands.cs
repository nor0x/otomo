using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;

namespace Otomo.Server.Sandboxes;

/// <summary>What <c>POST /api/sandboxes/{id}/…</c> asks for; progress arrives as <c>sandbox.status</c> events.</summary>
public enum SandboxCommand { Start, Stop, Restart, Rebuild }

/// <summary>
/// Runs sandbox commands in the background (the endpoints answer 202). One command per sandbox at a time: a second
/// one waits for the manager's lock anyway, so it is queued behind the first.
/// </summary>
public sealed partial class SandboxCommands(SandboxManager manager, IHostApplicationLifetime lifetime, ILogger<SandboxCommands> log)
{
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    /// <summary>The task of the last command of this sandbox (tests wait on it).</summary>
    public Task Last(Guid sandboxId) => _running.GetValueOrDefault(sandboxId) ?? Task.CompletedTask;

    public void Run(Guid sandboxId, SandboxCommand command)
    {
        var previous = Last(sandboxId);
        var next = Task.Run(async () =>
        {
            await previous.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            var ct = lifetime.ApplicationStopping;
            try
            {
                switch (command)
                {
                    case SandboxCommand.Start:
                        await manager.EnsureRunningAsync(sandboxId, recreate: false, ct);
                        break;
                    case SandboxCommand.Stop:
                        await manager.StopAsync(sandboxId, Core.SandboxStatus.Stopped, ct);
                        break;
                    case SandboxCommand.Restart:
                        await manager.StopAsync(sandboxId, Core.SandboxStatus.Stopped, ct);
                        await manager.EnsureRunningAsync(sandboxId, recreate: false, ct);
                        break;
                    case SandboxCommand.Rebuild:
                        await manager.EnsureRunningAsync(sandboxId, recreate: true, ct);
                        break;
                }
            }
            catch (OtomoException ex)
            {
                // The row carries the error and the UI got a sandbox.status event.
                LogFailed(ex, command, sandboxId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The server is stopping.
            }
        }, CancellationToken.None);
        _running[sandboxId] = next;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox command {Command} for {SandboxId} failed")]
    private partial void LogFailed(Exception ex, SandboxCommand command, Guid sandboxId);
}
