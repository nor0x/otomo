using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>Table <c>jobs</c>.</summary>
public class Job : WorkspaceEntity, IConcurrencyStamped, IArchivable
{
    public Guid AgentId { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>Prompt with <c>{{variable}}</c> placeholders (spec 16 §4).</summary>
    public string PromptTemplate { get; set; } = "";
    public JobThreadPolicy ThreadPolicy { get; set; }
    public Guid? FixedThreadId { get; set; }
    public Guid? OutputTypeId { get; set; }
    public JobConcurrencyPolicy ConcurrencyPolicy { get; set; }
    public int MaxAttempts { get; set; } = 1;
    public int TimeoutMinutes { get; set; } = 60;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? ArchivedAt { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>job_triggers</c>.</summary>
public class JobTrigger : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid JobId { get; set; }
    public JobTriggerKind Kind { get; set; }
    public string? CronExpression { get; set; }
    public string? TimeZone { get; set; }
    public string? WebhookTokenHash { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? NextFireAt { get; set; }
    public DateTimeOffset? LastFiredAt { get; set; }
    public Guid? DurableTaskId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Table <c>job_runs</c>; OccurrenceKey is unique per job.</summary>
public class JobRun : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid JobId { get; set; }
    public Guid? TriggerId { get; set; }
    public JobTriggerKind TriggerKind { get; set; }

    /// <summary>Cron instant or webhook delivery ID.</summary>
    public string OccurrenceKey { get; set; } = "";
    public JobRunStatus Status { get; set; } = JobRunStatus.Queued;
    public int Attempt { get; set; } = 1;
    public JsonElement? Input { get; set; }
    public Guid? ThreadId { get; set; }
    public Guid? RunId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
