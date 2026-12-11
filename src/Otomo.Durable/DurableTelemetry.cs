using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Otomo.Durable;

/// <summary>Spans and metrics of the harness (spec 07 §6.8).</summary>
public static class DurableTelemetry
{
    public const string Name = "Otomo.Durable";

    public static readonly ActivitySource Source = new(Name);

    public static readonly Meter Meter = new(Name);

    private static readonly ConcurrentDictionary<DurableHarness, byte> Harnesses = new();

    internal static readonly Histogram<double> PhaseDuration = Meter.CreateHistogram<double>("durable.phase.duration", "ms", "Duration of one phase execution");

    internal static readonly Histogram<double> CommitDuration = Meter.CreateHistogram<double>("durable.commit.duration", "ms", "Duration of one storage commit");

    internal static readonly Counter<long> Restarts = Meter.CreateCounter<long>("durable.task.restarts", description: "Tasks reclaimed after their lease expired");

    static DurableTelemetry()
    {
        Meter.CreateObservableGauge("durable.tasks.running", () => (long)Harnesses.Keys.Sum(h => h.RunningCount), description: "Phases running in this process");
        Meter.CreateObservableGauge("durable.tasks.sleeping", () => (long)Harnesses.Keys.Sum(h => h.CachedCounts.GetValueOrDefault(DurableTaskStatus.Sleeping)),
            description: "Sleeping tasks (refreshed every 30 s)");
    }

    internal static void Track(DurableHarness harness) => Harnesses.TryAdd(harness, 0);

    internal static void Untrack(DurableHarness harness) => Harnesses.TryRemove(harness, out _);
}
