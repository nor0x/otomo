using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

/// <summary>Spec 31 §4.</summary>
public sealed class MemoryItemConfiguration() : WorkspaceEntityConfiguration<MemoryItem>("memory_items")
{
    protected override void ConfigureEntity(EntityTypeBuilder<MemoryItem> builder)
    {
        builder.Property(e => e.Text).HasMaxLength(MemoryItem.MaxTextLength);
        builder.Property(e => e.Provenance).HasJsonConversion();
        builder.Property(e => e.IdempotencyKey).HasMaxLength(200);
        builder.Property(e => e.Embedding!).HasConversion(new FloatVectorConverter(), new FloatVectorComparer());
        builder.Property(e => e.EmbeddingModel).HasMaxLength(300);
        builder.Property(e => e.StaleReason).HasMaxLength(500);
        builder.HasIndex(e => new { e.AgentId, e.Status });
        builder.HasIndex(e => new { e.AgentId, e.UserId });
        builder.HasIndex(e => new { e.AgentId, e.IdempotencyKey }).IsUnique().HasFilter("idempotency_key IS NOT NULL");
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class MemoryReflectionConfiguration() : WorkspaceEntityConfiguration<MemoryReflection>("memory_reflections")
{
    protected override void ConfigureEntity(EntityTypeBuilder<MemoryReflection> builder)
    {
        builder.Property(e => e.OccurrenceKey).HasMaxLength(64);
        builder.Property(e => e.Report).HasJsonConversion();
        builder.Property(e => e.ErrorCode).HasMaxLength(64);
        builder.HasIndex(e => new { e.AgentId, e.OccurrenceKey }).IsUnique();
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}
