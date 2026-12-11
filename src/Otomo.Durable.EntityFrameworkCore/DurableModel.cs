using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Otomo.Durable.EntityFrameworkCore;

// Rows of the durable_* tables (spec 07 §4). JSON is stored as text (jsonb on PostgreSQL); column names come from the
// context's naming convention (snake_case in otomo).

internal sealed class DurableConversationRow
{
    public Guid Id { get; set; }
    public long NextSeq { get; set; } = 1;
    public string? Metadata { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

internal sealed class DurableEntryRow
{
    public Guid ConversationId { get; set; }
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public Guid? RunId { get; set; }
    public EntryState State { get; set; }
    public Guid? TaskId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class DurableStateDocRow
{
    public Guid ScopeId { get; set; }
    public string Name { get; set; } = "";
    public long Version { get; set; }
    public string Value { get; set; } = "null";
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class DurableTaskRow
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public int KindVersion { get; set; }
    public Guid? ConversationId { get; set; }
    public Guid? ParentTaskId { get; set; }
    public DurableTaskStatus Status { get; set; }
    public string Phase { get; set; } = "";
    public string State { get; set; } = "{}";
    public int RestartCount { get; set; }
    public int PhaseAttempt { get; set; }
    public DateTimeOffset? WakeAt { get; set; }
    public string? Waits { get; set; }
    public bool CancelRequested { get; set; }
    public string? CancelReason { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public int Priority { get; set; }
    public string? Result { get; set; }
    public string? Error { get; set; }
    public long RowVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

internal sealed class DurableSubmissionRow
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public string RequestId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public SubmissionStatus Status { get; set; }
    public Guid? TaskId { get; set; }
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class DurableSignalRow
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public string? Value { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class DurableMemoRow
{
    public Guid TaskId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "null";
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class DurableOutboxRow
{
    public long Id { get; set; }
    public string Topic { get; set; } = "";
    public string Type { get; set; } = "";
    public string Data { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
}

public static class DurableModelBuilderExtensions
{
    /// <summary>
    /// Adds the <c>durable_*</c> tables to a context's model (spec 07 §4). Pass <c>"jsonb"</c> as
    /// <paramref name="jsonColumnType"/> on PostgreSQL.
    /// </summary>
    public static ModelBuilder ApplyDurableModel(this ModelBuilder builder, string? jsonColumnType = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        void Json<T>(EntityTypeBuilder<T> e, params string[] properties) where T : class
        {
            if (jsonColumnType is null)
            {
                return;
            }
            foreach (var p in properties)
            {
                e.Property(p).HasColumnType(jsonColumnType);
            }
        }

        builder.Entity<DurableConversationRow>(e =>
        {
            e.ToTable("durable_conversations");
            e.HasKey(x => x.Id);
            e.Property(x => x.NextSeq).HasDefaultValue(1L).IsConcurrencyToken();
            Json(e, nameof(DurableConversationRow.Metadata));
        });

        builder.Entity<DurableEntryRow>(e =>
        {
            e.ToTable("durable_entries");
            e.HasKey(x => new { x.ConversationId, x.Seq });
            e.HasIndex(x => x.Id).IsUnique();
            e.Property(x => x.Type).HasMaxLength(64);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(16);
            Json(e, nameof(DurableEntryRow.Payload));
        });

        builder.Entity<DurableStateDocRow>(e =>
        {
            e.ToTable("durable_state_docs");
            e.HasKey(x => new { x.ScopeId, x.Name });
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Version).IsConcurrencyToken();
            Json(e, nameof(DurableStateDocRow.Value));
        });

        builder.Entity<DurableTaskRow>(e =>
        {
            e.ToTable("durable_tasks");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(64);
            e.Property(x => x.Phase).HasMaxLength(64);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.LeaseOwner).HasMaxLength(64);
            e.Property(x => x.CancelReason).HasMaxLength(512);
            e.Property(x => x.Priority).HasDefaultValue(100);
            e.Property(x => x.RowVersion).IsConcurrencyToken();
            e.HasIndex(x => new { x.Status, x.WakeAt });
            e.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
            e.HasIndex(x => x.ParentTaskId);
            e.HasIndex(x => x.ConversationId);
            Json(e, nameof(DurableTaskRow.State), nameof(DurableTaskRow.Waits), nameof(DurableTaskRow.Result), nameof(DurableTaskRow.Error));
        });

        builder.Entity<DurableSubmissionRow>(e =>
        {
            e.ToTable("durable_submissions");
            e.HasKey(x => x.Id);
            e.Property(x => x.RequestId).HasMaxLength(64);
            e.Property(x => x.Type).HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(x => new { x.ConversationId, x.RequestId }).IsUnique();
            e.HasIndex(x => x.TaskId);
            Json(e, nameof(DurableSubmissionRow.Payload), nameof(DurableSubmissionRow.Result));
        });

        builder.Entity<DurableSignalRow>(e =>
        {
            e.ToTable("durable_signals");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Key).HasMaxLength(128);
            e.HasIndex(x => new { x.TaskId, x.Name, x.Key }).IsUnique();
            e.HasIndex(x => x.ConsumedAt);
            Json(e, nameof(DurableSignalRow.Value));
        });

        builder.Entity<DurableMemoRow>(e =>
        {
            e.ToTable("durable_memos");
            e.HasKey(x => new { x.TaskId, x.Key });
            e.Property(x => x.Key).HasMaxLength(128);
            Json(e, nameof(DurableMemoRow.Value));
        });

        builder.Entity<DurableOutboxRow>(e =>
        {
            e.ToTable("durable_outbox");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.Topic).HasMaxLength(128);
            e.Property(x => x.Type).HasMaxLength(64);
            e.HasIndex(x => x.PublishedAt);
            Json(e, nameof(DurableOutboxRow.Data));
        });

        return builder;
    }
}
