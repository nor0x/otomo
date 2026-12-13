using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Serilog.Debugging;
using Serilog.Events;

namespace Otomo.Server.Observability;

/// <summary>
/// Writes the <see cref="DatabaseLogSink"/> queue to <c>log_events</c> in batches, once the database is migrated. A
/// batch that cannot be written is dropped (reported through Serilog's self log), so a broken database never backs
/// logging up.
/// </summary>
internal sealed class DatabaseLogWriter(DatabaseLogSink sink, IServiceScopeFactory scopes, DatabaseInitializer database) : BackgroundService
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Events wait in the queue until the schema exists.
        while (!database.IsReady)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
        }
        var reader = sink.Reader;
        var batch = new List<LogEvent>(sink.BatchSize);
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                while (batch.Count < sink.BatchSize && reader.TryRead(out var e))
                {
                    batch.Add(e);
                }
                await WriteAsync(batch, stoppingToken);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: what is still queued is written in StopAsync.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!database.IsReady)
        {
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FlushTimeout);
        var batch = new List<LogEvent>(sink.BatchSize);
        while (sink.Reader.TryRead(out var e))
        {
            batch.Add(e);
            if (batch.Count == sink.BatchSize)
            {
                await WriteAsync(batch, timeout.Token);
                batch.Clear();
            }
        }
        await WriteAsync(batch, timeout.Token);
    }

    private async Task WriteAsync(List<LogEvent> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }
        using var suppress = DatabaseLogSink.Suppress();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            db.LogEvents.AddRange(batch.Select(DatabaseLogSink.ToRow));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SelfLog.WriteLine("Could not write {0} log events to the database: {1}", batch.Count, ex.Message);
        }
    }
}

/// <summary>
/// Retention (spec 18 §6): deletes <c>log_events</c> older than the workspace's <c>RetentionDays</c> (events without a
/// workspace follow the default workspace) and <c>usage_records</c> older than 400 days.
/// </summary>
public static class Retention
{
    public static readonly TimeSpan UsageRecordAge = TimeSpan.FromDays(400);

    public static async Task<(int LogEvents, int UsageRecords)> RunAsync(OtomoDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var logs = 0;
        var workspaces = await db.Workspaces.IgnoreQueryFilters().Select(w => new { w.Id, w.Settings }).ToListAsync(ct);
        foreach (var workspace in workspaces)
        {
            var cutoff = now - TimeSpan.FromDays(Math.Max(1, workspace.Settings.RetentionDays));
            var id = workspace.Id;
            logs += await db.LogEvents
                .Where(e => (e.WorkspaceId == id || (e.WorkspaceId == null && id == WellKnownIds.DefaultWorkspace)) && e.Timestamp < cutoff)
                .ExecuteDeleteAsync(ct);
        }
        var usageCutoff = now - UsageRecordAge;
        var usage = await db.UsageRecords.IgnoreQueryFilters().Where(u => u.CreatedAt < usageCutoff).ExecuteDeleteAsync(ct);
        return (logs, usage);
    }
}

/// <summary>Runs <see cref="Retention"/> after startup and then once a day.</summary>
internal sealed class RetentionService(IServiceScopeFactory scopes, TimeProvider time, DatabaseInitializer database,
    Microsoft.Extensions.Logging.ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!database.IsReady)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken);
        }
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var (logs, usage) = await Retention.RunAsync(scope.ServiceProvider.GetRequiredService<OtomoDbContext>(), time.GetUtcNow(), stoppingToken);
                if (logs + usage > 0)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger,
                        "Retention deleted {LogEvents} log events and {UsageRecords} usage records", logs, usage);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger, ex, "Retention failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
