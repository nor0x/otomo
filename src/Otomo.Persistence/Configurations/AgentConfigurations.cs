using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class AgentConfiguration() : WorkspaceEntityConfiguration<Agent>("agents")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Agent> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Slug).HasMaxLength(64);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.Property(e => e.SourceTemplateKey).HasMaxLength(64);
        builder.Property(e => e.Appearance).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Slug }).IsUnique();
        // CurrentVersionId and SandboxId are plain columns: a foreign key would make agent and version
        // depend on each other, which EF cannot insert in one save.
    }
}

public sealed class AgentVersionConfiguration : IEntityTypeConfiguration<AgentVersion>
{
    public void Configure(EntityTypeBuilder<AgentVersion> builder)
    {
        builder.ToTable("agent_versions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Config).HasJsonConversion();
        builder.Property(e => e.ChangeNote).HasMaxLength(500);
        builder.HasIndex(e => new { e.AgentId, e.Number }).IsUnique();
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class AgentRuntimeStateConfiguration : IEntityTypeConfiguration<AgentRuntimeState>
{
    public void Configure(EntityTypeBuilder<AgentRuntimeState> builder)
    {
        builder.ToTable("agent_runtime_states");
        builder.HasKey(e => e.AgentId);
        builder.Property(e => e.CurrentActivity).HasMaxLength(200);
        builder.Property(e => e.LastErrorCode).HasMaxLength(64);
        builder.HasOne<Agent>().WithOne().HasForeignKey<AgentRuntimeState>(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
    }
}
