using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Runtime;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;
using LogEventEntity = Otomo.Core.Entities.LogEvent;

namespace Otomo.Server.Observability;

/// <summary><c>Otomo:Logging</c> (spec 18 §8).</summary>
public sealed class OtomoLoggingOptions
{
    public const string Section = "Otomo:Logging";

    /// <summary>The lowest level written to <c>log_events</c>; agent categories inside an agent's work get every level.</summary>
    public string DatabaseMinimumLevel { get; set; } = "Information";

    /// <summary>Events waiting for the database; when full, the oldest are dropped.</summary>
    public int DatabaseQueueCapacity { get; set; } = 10_000;

    public int DatabaseBatchSize { get; set; } = 500;

    /// <summary>Parses Serilog and Microsoft.Extensions.Logging level names.</summary>
    public static LogEventLevel ParseLevel(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "trace" or "verbose" => LogEventLevel.Verbose,
        "debug" => LogEventLevel.Debug,
        "warning" => LogEventLevel.Warning,
        "error" => LogEventLevel.Error,
        "critical" or "fatal" => LogEventLevel.Fatal,
        _ => LogEventLevel.Information,
    };
}

/// <summary>
/// The <c>log_events</c> sink (spec 18 §5.1): <see cref="Emit"/> only puts the event into a bounded queue, so logging
/// never waits for the database; when the queue is full the oldest event is dropped and counted.
/// <see cref="DatabaseLogWriter"/> writes the queue in batches.
/// </summary>
public sealed class DatabaseLogSink : ILogEventSink
{
    private static readonly AsyncLocal<bool> Suppressed = new();
    private static readonly Counter<long> DroppedCounter = OtomoServerTelemetry.Meter.CreateCounter<long>(
        "otomo.logs.dropped", description: "Log events dropped because the database queue was full");

    private readonly Channel<LogEvent> _queue;
    private readonly LogEventLevel _minimum;
    private long _dropped;

    public DatabaseLogSink(IOptions<OtomoLoggingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _minimum = OtomoLoggingOptions.ParseLevel(options.Value.DatabaseMinimumLevel);
        BatchSize = Math.Max(1, options.Value.DatabaseBatchSize);
        _queue = Channel.CreateBounded<LogEvent>(
            new BoundedChannelOptions(Math.Max(1, options.Value.DatabaseQueueCapacity))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ =>
            {
                Interlocked.Increment(ref _dropped);
                DroppedCounter.Add(1);
            });
    }

    /// <summary>Events dropped because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public int BatchSize { get; }

    internal ChannelReader<LogEvent> Reader => _queue.Reader;

    /// <summary>Events written in this async flow are not stored (the writer's own database calls).</summary>
    public static IDisposable Suppress()
    {
        var previous = Suppressed.Value;
        Suppressed.Value = true;
        return new Restore(previous);
    }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (Suppressed.Value || !Accepts(logEvent))
        {
            return;
        }
        _queue.Writer.TryWrite(logEvent);
    }

    /// <summary>The minimum level, or any level for the agent categories when the event belongs to an agent.</summary>
    public bool Accepts(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Level >= _minimum)
        {
            return true;
        }
        return logEvent.Properties.ContainsKey(RuntimeLogScope.AgentId)
            && Category(logEvent) is { } category
            && OtomoLogging.AgentCategories.Any(c => category == c || category.StartsWith(c + ".", StringComparison.Ordinal));
    }

    internal void Complete() => _queue.Writer.TryComplete();

    // ---------- mapping ----------

    private static readonly HashSet<string> Promoted = new(StringComparer.Ordinal)
    {
        Constants.SourceContextPropertyName, RuntimeLogScope.WorkspaceId, RuntimeLogScope.AgentId, RuntimeLogScope.RunId,
        "SandboxId", RuntimeLogScope.TraceId,
    };

    private static readonly JsonValueFormatter Formatter = new(typeTagName: null);

    /// <summary>The row for an event: promoted IDs in their columns, the other properties as a JSON object.</summary>
    public static LogEventEntity ToRow(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var category = Category(e) ?? "";
        var properties = e.Properties.Where(p => !Promoted.Contains(p.Key)).ToList();
        JsonElement? json = null;
        if (properties.Count > 0)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            writer.Write('{');
            var first = true;
            foreach (var (name, value) in properties)
            {
                if (!first)
                {
                    writer.Write(',');
                }
                first = false;
                JsonValueFormatter.WriteQuotedJsonString(name, writer);
                writer.Write(':');
                Formatter.Format(value, writer);
            }
            writer.Write('}');
            json = JsonElement.Parse(writer.ToString());
        }
        return new LogEventEntity
        {
            WorkspaceId = GuidOf(e, RuntimeLogScope.WorkspaceId),
            Timestamp = e.Timestamp.ToUniversalTime(),
            Level = e.Level switch
            {
                LogEventLevel.Verbose => LogLevelName.Trace,
                LogEventLevel.Debug => LogLevelName.Debug,
                LogEventLevel.Information => LogLevelName.Information,
                LogEventLevel.Warning => LogLevelName.Warning,
                LogEventLevel.Error => LogLevelName.Error,
                _ => LogLevelName.Critical,
            },
            Category = category.Length > 200 ? category[..200] : category,
            Message = e.RenderMessage(CultureInfo.InvariantCulture),
            Exception = e.Exception?.ToString(),
            AgentId = GuidOf(e, RuntimeLogScope.AgentId),
            RunId = GuidOf(e, RuntimeLogScope.RunId),
            SandboxId = GuidOf(e, "SandboxId"),
            TraceId = (e.Properties.TryGetValue(RuntimeLogScope.TraceId, out var t) && t is ScalarValue { Value: string trace } ? trace : e.TraceId?.ToHexString()) is { Length: 32 } id
                ? id
                : null,
            Properties = json,
        };
    }

    private static string? Category(LogEvent e) =>
        e.Properties.TryGetValue(Constants.SourceContextPropertyName, out var value) && value is ScalarValue { Value: string s } ? s : null;

    private static Guid? GuidOf(LogEvent e, string name) =>
        e.Properties.TryGetValue(name, out var value) && value is ScalarValue scalar
            ? scalar.Value switch
            {
                Guid g => g,
                string s when Guid.TryParse(s, out var g) => g,
                _ => null,
            }
            : null;

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Suppressed.Value = previous;
    }
}
