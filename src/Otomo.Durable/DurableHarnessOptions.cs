using System.Text.Json;

namespace Otomo.Durable;

/// <summary>Harness settings (spec 07 §8, <c>Otomo:Scheduler:*</c>).</summary>
public sealed class DurableHarnessOptions
{
    public const string Section = "Otomo:Scheduler";

    /// <summary>Concurrent task phases.</summary>
    public int MaxConcurrency { get; set; } = 16;

    public int PollIntervalMs { get; set; } = 1000;

    public int StreamFlushIntervalMs { get; set; } = 100;

    /// <summary>Attempts of one phase that throws before the task fails with <c>phase_failed</c>.</summary>
    public int MaxPhaseAttempts { get; set; } = 3;

    /// <summary>Waits before retrying a phase that threw: 1 s, 5 s, 30 s (spec 07 §6.5).</summary>
    public IReadOnlyList<TimeSpan> PhaseRetryDelays { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <summary>Terminal tasks older than this lose their memos and consumed signals.</summary>
    public TimeSpan TaskRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Published outbox rows older than this are deleted.</summary>
    public TimeSpan OutboxRetention { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The hosted service starts the scheduler; false for tools that only build the service graph.</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>Scheduler instance ID; generated as <c>machine-pid-random</c> when empty.</summary>
    public string? OwnerId { get; set; }

    public JsonSerializerOptions Json { get; set; } = DurableJson.Options;

    public TimeSpan PollInterval => TimeSpan.FromMilliseconds(Math.Max(10, PollIntervalMs));

    public TimeSpan StreamFlushInterval => TimeSpan.FromMilliseconds(Math.Max(1, StreamFlushIntervalMs));
}
