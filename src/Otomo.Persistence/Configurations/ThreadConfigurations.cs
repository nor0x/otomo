using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;

namespace Otomo.Persistence.Configurations;

public sealed class AgentThreadConfiguration() : WorkspaceEntityConfiguration<AgentThread>("threads")
{
    protected override void ConfigureEntity(EntityTypeBuilder<AgentThread> builder)
    {
        builder.Property(e => e.Title).HasMaxLength(200);
        builder.Property(e => e.ExternalSessionId).HasMaxLength(200);
        builder.HasIndex(e => new { e.WorkspaceId, e.AgentId, e.ArchivedAt, e.LastEntryAt }).IsDescending(false, false, false, true);
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// <c>thread_guests</c> (spec 23 §4.2). Deleting the host thread or the guest thread deletes the row; the other thread stays.
/// </summary>
public sealed class ThreadGuestConfiguration : IEntityTypeConfiguration<ThreadGuest>
{
    public void Configure(EntityTypeBuilder<ThreadGuest> builder)
    {
        builder.ToTable("thread_guests");
        builder.Ignore(e => e.Id);
        builder.HasKey(e => new { e.ThreadId, e.AgentId });
        builder.HasIndex(e => e.GuestThreadId).IsUnique();
        builder.HasIndex(e => new { e.WorkspaceId, e.AgentId, e.LastTurnAt }).IsDescending(false, false, true);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(e => e.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AgentThread>().WithMany().HasForeignKey(e => e.ThreadId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AgentThread>().WithMany().HasForeignKey(e => e.GuestThreadId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RunConfiguration() : WorkspaceEntityConfiguration<Run>("runs")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Run> builder)
    {
        builder.Property(e => e.ErrorCode).HasMaxLength(64);
        builder.Property(e => e.TraceId).HasMaxLength(32);
        builder.HasIndex(e => new { e.WorkspaceId, e.AgentId, e.CreatedAt }).IsDescending(false, false, true);
        builder.HasIndex(e => new { e.ThreadId, e.CreatedAt });
        builder.HasIndex(e => e.Status);
        builder.HasOne<AgentThread>().WithMany().HasForeignKey(e => e.ThreadId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RunStepConfiguration : IEntityTypeConfiguration<RunStep>
{
    public void Configure(EntityTypeBuilder<RunStep> builder)
    {
        builder.ToTable("run_steps");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.ModelId).HasMaxLength(200);
        builder.Property(e => e.FinishReason).HasMaxLength(32);
        builder.HasIndex(e => new { e.RunId, e.Index }).IsUnique();
        builder.HasOne<Run>().WithMany().HasForeignKey(e => e.RunId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ToolCallConfiguration : IEntityTypeConfiguration<ToolCall>
{
    public void Configure(EntityTypeBuilder<ToolCall> builder)
    {
        builder.ToTable("tool_calls");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.ProviderCallId).HasMaxLength(128);
        builder.Property(e => e.ToolName).HasMaxLength(128);
        builder.Property(e => e.ResultPreview).HasMaxLength(1000);
        builder.HasIndex(e => e.RunId);
        builder.HasOne<Run>().WithMany().HasForeignKey(e => e.RunId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class InputRequestConfiguration() : WorkspaceEntityConfiguration<InputRequest>("input_requests")
{
    protected override void ConfigureEntity(EntityTypeBuilder<InputRequest> builder)
    {
        builder.HasIndex(e => new { e.WorkspaceId, e.Status, e.CreatedAt });
        builder.HasIndex(e => e.ThreadId);
    }
}
