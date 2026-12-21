using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Durable;

namespace Otomo.Server.CliAccounts;

/// <summary>Accounts whose limits a run's commit changed (spec 28 §6.7); drained by <see cref="CliAccountBroadcaster"/>.</summary>
public sealed class CliAccountChanges
{
    private readonly ConcurrentDictionary<Guid, byte> _dirty = new();

    public void Mark(Guid accountId) => _dirty[accountId] = 0;

    public IReadOnlyList<Guid> Take()
    {
        var ids = _dirty.Keys.ToList();
        foreach (var id in ids)
        {
            _dirty.TryRemove(id, out _);
        }
        return ids;
    }
}

/// <summary>
/// After commits that changed an account's limits: <c>cliAccount.updated</c> and the limit notifications (spec 28 §6.7,
/// §6.8). The projection marks the account while its transaction is open, so each marked account is handled on the next
/// two commit notifications: the second read is certain to see the committed state. Both steps are idempotent.
/// </summary>
internal sealed partial class CliAccountBroadcaster(CliAccountChanges changes, CliAccountService accounts, ILogger<CliAccountBroadcaster> log)
    : BackgroundService, IOutboxListener
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private IReadOnlyList<Guid> _recheck = [];

    public void OnOutboxWritten()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var marked = changes.Take();
            var ids = marked.Concat(_recheck).Distinct().ToList();
            _recheck = marked;
            foreach (var id in ids)
            {
                try
                {
                    await accounts.LimitsObservedAsync(id, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex, id);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Handling new limits of CLI account {AccountId} failed")]
    private partial void LogFailed(Exception ex, Guid accountId);
}
