using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Durable;

namespace Otomo.Server.Realtime;

/// <summary>
/// Publishes the durable outbox to SignalR (spec 07 §5.7, spec 03 §5.7): rows left over from before a restart on start,
/// then whenever a commit emits events (in-process notification) and every few seconds as a fallback.
/// </summary>
internal sealed class EventBroadcaster(IDurableStorage storage, IHubContext<EventsHub> hub, TimeProvider time, ILogger<EventBroadcaster> log, ILogger<OutboxDispatcher> dispatcherLog)
    : BackgroundService, IOutboxListener
{
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly OutboxDispatcher _dispatcher = new(storage, time, dispatcherLog);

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
                await _dispatcher.DrainAsync(PublishAsync, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Reading the durable outbox failed");
            }
            try
            {
                await _wake.WaitAsync(FallbackInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async ValueTask PublishAsync(OutboxRecord row, CancellationToken ct)
    {
        var envelope = new OtomoEvent(Guid.CreateVersion7(), row.Type, row.CreatedAt, row.Topic, row.Data);
        await hub.Clients.Group(Topics.GroupFor(row.Topic, WellKnownIds.DefaultWorkspace)).SendAsync(EventsHub.ClientMethod, envelope, ct);
    }

    public override void Dispose()
    {
        _dispatcher.Dispose();
        _wake.Dispose();
        base.Dispose();
    }
}

/// <summary>Streaming deltas (<c>entry.delta</c>) straight to the thread's topic; never persisted (spec 03 §5.7).</summary>
internal sealed class HubEphemeralSink(IHubContext<EventsHub> hub, TimeProvider time) : IEphemeralSink
{
    public const string DeltaEvent = "entry.delta";

    public async ValueTask PublishDeltaAsync(Guid conversationId, long seq, object delta, CancellationToken ct)
    {
        // The thread's conversation has the thread's ID (spec 02).
        var data = JsonSerializer.SerializeToNode(delta, DurableJson.Options) as JsonObject ?? [];
        data["threadId"] = conversationId;
        data["seq"] = seq;
        var topic = Topics.Thread(conversationId);
        var envelope = new OtomoEvent(Guid.CreateVersion7(), DeltaEvent, time.GetUtcNow(), topic, data);
        await hub.Clients.Group(Topics.GroupFor(topic, WellKnownIds.DefaultWorkspace)).SendAsync(EventsHub.ClientMethod, envelope, ct);
    }
}

/// <summary>Ready while the durable scheduler runs; a storage fault stops it and the server must restart (spec 07 §6.5).</summary>
internal sealed class DurableHarnessReadyCheck(DurableHarness harness) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(harness.Fault is { } fault
            ? HealthCheckResult.Unhealthy("The durable scheduler stopped after a storage error; restart the server.", fault)
            : harness.IsRunning
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("The durable scheduler is not running."));
}
