using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Persistence;

namespace Otomo.Server.CliAccounts;

/// <summary>
/// Keeps one <c>otomo.cli.update</c> task per CLI account whose policy updates it (spec 28 §6.13): a subscription account
/// that is not <c>Manual</c>. The account row names the task in charge (<c>UpdateTaskId</c>), so an older task that has not
/// seen its cancel yet ends by itself. On start (and every <see cref="EnsureInterval"/>) it starts tasks that are missing or
/// ended, e.g. after a restore.
/// </summary>
public sealed partial class CliUpdateScheduler(
    IServiceScopeFactory scopes, IServiceProvider services, CliUpdateTaskDefinition task, TimeProvider time, ILogger<CliUpdateScheduler> log) : BackgroundService
{
    /// <summary>Resolved on use: the harness's outbox listeners reach this scheduler through the account service.</summary>
    private DurableHarness Harness => services.GetRequiredService<DurableHarness>();

    public static readonly TimeSpan FirstEnsureDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan EnsureInterval = TimeSpan.FromHours(6);

    /// <summary>After an account was created, or its policy changed: a new task when it should have one, none otherwise.</summary>
    public async Task SyncAsync(Guid accountId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        var account = await db.CliAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null)
        {
            return;
        }
        if (account.UpdateTaskId is { } previous)
        {
            await Harness.CancelTaskAsync(previous, "The CLI account's update policy changed.", ct);
        }
        Guid? taskId = null;
        if (Wants(account.Auth, account.UpdatePolicy))
        {
            taskId = Guid.CreateVersion7(time.GetUtcNow());
            // The row names the task before it first runs, so the task never sees an older owner.
            await db.CliAccounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(u => u.SetProperty(a => a.UpdateTaskId, taskId), ct);
            await Harness.CommitAsync(tx => tx.StartTask(task, CliUpdateTaskDefinition.NewState(accountId), new StartTaskOptions(TaskId: taskId)), ct);
            return;
        }
        await db.CliAccounts.Where(a => a.Id == accountId).ExecuteUpdateAsync(u => u.SetProperty(a => a.UpdateTaskId, taskId), ct);
    }

    /// <summary>Before an account is deleted.</summary>
    public async Task StopAsync(Guid? taskId, CancellationToken ct)
    {
        if (taskId is { } id)
        {
            await Harness.CancelTaskAsync(id, "The CLI account was deleted.", ct);
        }
    }

    /// <summary>Starts the tasks that should run but do not (missing, ended or failed). Returns how many it started.</summary>
    public async Task<int> EnsureAllAsync(CancellationToken ct)
    {
        List<(Guid Id, Guid? TaskId)> accounts;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            accounts = [.. (await db.CliAccounts.AsNoTracking()
                .Where(a => a.Auth == CliAccountAuth.Subscription && a.UpdatePolicy != CliUpdatePolicy.Manual)
                .Select(a => new { a.Id, a.UpdateTaskId }).ToListAsync(ct)).Select(a => (a.Id, a.UpdateTaskId))];
        }
        var started = 0;
        foreach (var (id, taskId) in accounts)
        {
            var current = taskId is { } t ? await Harness.GetTaskAsync(t, ct) : null;
            if (current is null || current.Status is DurableTaskStatus.Completed or DurableTaskStatus.Failed or DurableTaskStatus.Cancelled)
            {
                await SyncAsync(id, ct);
                started++;
            }
        }
        return started;
    }

    public static bool Wants(CliAccountAuth auth, CliUpdatePolicy policy) => auth == CliAccountAuth.Subscription && policy != CliUpdatePolicy.Manual;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstEnsureDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, time, stoppingToken);
                if (await EnsureAllAsync(stoppingToken) is > 0 and var count)
                {
                    LogStarted(count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                LogFailed(e);
            }
            delay = EnsureInterval;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Started {Count} CLI update task(s)")]
    private partial void LogStarted(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking the CLI update tasks failed")]
    private partial void LogFailed(Exception e);
}
