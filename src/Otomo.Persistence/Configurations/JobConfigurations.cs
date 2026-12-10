using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;

namespace Otomo.Persistence.Configurations;

public sealed class JobConfiguration() : WorkspaceEntityConfiguration<Job>("jobs")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Job> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class JobTriggerConfiguration : IEntityTypeConfiguration<JobTrigger>
{
    public void Configure(EntityTypeBuilder<JobTrigger> builder)
    {
        builder.ToTable("job_triggers");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.CronExpression).HasMaxLength(100);
        builder.Property(e => e.TimeZone).HasMaxLength(64);
        builder.Property(e => e.WebhookTokenHash).HasMaxLength(128);
        builder.HasOne<Job>().WithMany().HasForeignKey(e => e.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class JobRunConfiguration : IEntityTypeConfiguration<JobRun>
{
    public void Configure(EntityTypeBuilder<JobRun> builder)
    {
        builder.ToTable("job_runs");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.OccurrenceKey).HasMaxLength(200);
        builder.HasIndex(e => new { e.JobId, e.OccurrenceKey }).IsUnique();
        builder.HasOne<Job>().WithMany().HasForeignKey(e => e.JobId).OnDelete(DeleteBehavior.Cascade);
    }
}
