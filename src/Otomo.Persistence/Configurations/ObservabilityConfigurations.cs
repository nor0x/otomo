using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;

namespace Otomo.Persistence.Configurations;

public sealed class UsageRecordConfiguration() : WorkspaceEntityConfiguration<UsageRecord>("usage_records")
{
    protected override void ConfigureEntity(EntityTypeBuilder<UsageRecord> builder)
    {
        builder.Property(e => e.ModelId).HasMaxLength(200);
        builder.HasIndex(e => new { e.WorkspaceId, e.CreatedAt });
        builder.HasIndex(e => new { e.AgentId, e.CreatedAt });
        builder.HasIndex(e => new { e.ConnectionId, e.CreatedAt });
        builder.HasIndex(e => new { e.CliAccountId, e.CreatedAt });
    }
}

public sealed class LogEventConfiguration : IEntityTypeConfiguration<LogEvent>
{
    public void Configure(EntityTypeBuilder<LogEvent> builder)
    {
        builder.ToTable("log_events");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedOnAdd();
        builder.Property(e => e.Category).HasMaxLength(200);
        builder.Property(e => e.TraceId).HasMaxLength(32);
        builder.HasIndex(e => new { e.AgentId, e.Timestamp });
        builder.HasIndex(e => e.RunId);
        builder.HasIndex(e => e.Timestamp);
    }
}
