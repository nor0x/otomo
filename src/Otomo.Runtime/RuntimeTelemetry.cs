using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Otomo.Core;

namespace Otomo.Runtime;

/// <summary>
/// Spans and metrics of the runtime (spec 18 §5.2). Every run has a root activity <c>otomo.run</c> in a trace of its
/// own; its trace ID is stored on the run. The run's model calls (<c>otomo.step</c>, <c>otomo.compact</c>) and tool
/// calls (<c>otomo.tool</c>) are its children, also when they run in other phases, tasks or after a restart: they are
/// parented by the stored IDs, not by <see cref="Activity.Current"/>.
/// </summary>
public static class RuntimeTelemetry
{
    public const string Name = "Otomo.Runtime";

    public static readonly ActivitySource Source = new(Name);

    public static readonly Meter Meter = new(Name);

    internal static readonly Histogram<double> RunDuration = Meter.CreateHistogram<double>("otomo.runs.duration", "s",
        "Wall-clock time from a run's start to its end");

    internal static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>("otomo.tool.calls",
        description: "Finished tool calls by tool and status");

    /// <summary>Root activities of runs started in this process, until they end.</summary>
    private static readonly ConcurrentDictionary<Guid, Activity> RunActivities = new();

    /// <summary>Runs with a phase in this process since they started or the process did (sleeping ones included).</summary>
    private static readonly ConcurrentDictionary<Guid, byte> ActiveRuns = new();

    static RuntimeTelemetry()
    {
        Meter.CreateObservableGauge("otomo.runs.active", () => (long)ActiveRuns.Count, description: "Runs that have started and not ended");
    }

    /// <summary>Starts the root activity of a run. Without a listener the IDs are still made up, so logs can name the trace.</summary>
    public static (string TraceId, string SpanId) StartRun(Guid runId, Guid agentId, Guid threadId, RunOrigin origin)
    {
        if (RunActivities.TryGetValue(runId, out var existing))
        {
            return (existing.TraceId.ToHexString(), existing.SpanId.ToHexString());
        }
        var previous = Activity.Current;
        Activity.Current = null; // a new trace, not a child of the scheduler's phase span
        try
        {
            var activity = Source.StartActivity("otomo.run", ActivityKind.Internal, default(ActivityContext),
            [
                new("otomo.run.id", runId.ToString()),
                new("otomo.agent.id", agentId.ToString()),
                new("otomo.thread.id", threadId.ToString()),
                new("otomo.run.origin", origin.ToString()),
            ]);
            if (activity is null)
            {
                return (ActivityTraceId.CreateRandom().ToHexString(), ActivitySpanId.CreateRandom().ToHexString());
            }
            RunActivities[runId] = activity;
            return (activity.TraceId.ToHexString(), activity.SpanId.ToHexString());
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    public static void MarkActive(Guid runId) => ActiveRuns.TryAdd(runId, 0);

    /// <summary>Ends the run's root activity (if this process started it) and records its duration once.</summary>
    public static void EndRun(Guid runId, RunStatus status, string? errorCode, TimeSpan? duration, long inputTokens, long outputTokens, long costMicroUsd)
    {
        var wasActive = ActiveRuns.TryRemove(runId, out _);
        if (wasActive && duration is { } d)
        {
            RunDuration.Record(d.TotalSeconds, new KeyValuePair<string, object?>("otomo.run.status", status.ToString()));
        }
        if (RunActivities.TryRemove(runId, out var activity))
        {
            activity.SetTag("otomo.run.status", status.ToString());
            activity.SetTag("gen_ai.usage.input_tokens", inputTokens);
            activity.SetTag("gen_ai.usage.output_tokens", outputTokens);
            activity.SetTag("otomo.cost_usd", costMicroUsd / 1_000_000d);
            if (errorCode is not null)
            {
                activity.SetTag("error.type", errorCode);
            }
            if (status == RunStatus.Failed)
            {
                activity.SetStatus(ActivityStatusCode.Error, errorCode);
            }
            activity.Stop();
        }
    }

    /// <summary>A child of the run's root span; it becomes <see cref="Activity.Current"/> for the caller.</summary>
    public static Activity? StartChild(string name, string? traceId, string? parentSpanId)
    {
        var parent = default(ActivityContext);
        if (traceId is { Length: 32 } && parentSpanId is { Length: 16 })
        {
            parent = new ActivityContext(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateFromString(parentSpanId), ActivityTraceFlags.Recorded);
        }
        return Source.StartActivity(name, ActivityKind.Internal, parent);
    }

    internal static void CountToolCall(string tool, ToolCallStatus status) =>
        ToolCalls.Add(1, new KeyValuePair<string, object?>("gen_ai.tool.name", tool), new KeyValuePair<string, object?>("otomo.tool.status", status.ToString()));
}
