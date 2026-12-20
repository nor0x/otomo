using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class SandboxConfiguration() : WorkspaceEntityConfiguration<Sandbox>("sandboxes")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Sandbox> builder)
    {
        builder.Property(e => e.TemplateRevision).HasMaxLength(64);
        builder.Property(e => e.ProviderRef).HasMaxLength(128);
        builder.Property(e => e.ImageTag).HasMaxLength(200);
        builder.Property(e => e.VolumeName).HasMaxLength(128);
        builder.Property(e => e.LastErrorCode).HasMaxLength(64);
        builder.Property(e => e.Resources).HasJsonConversion();
        builder.Property(e => e.MountRevision).HasMaxLength(64);
        // One sandbox per agent; account sandboxes have no agent (nulls are distinct in a unique index on both providers).
        builder.HasIndex(e => e.AgentId).IsUnique();
        builder.HasIndex(e => e.CliAccountId);
        builder.HasOne<Agent>().WithMany().HasForeignKey(e => e.AgentId).IsRequired(false).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SandboxTemplateConfiguration() : WorkspaceEntityConfiguration<SandboxTemplate>("sandbox_templates")
{
    protected override void ConfigureEntity(EntityTypeBuilder<SandboxTemplate> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.Property(e => e.BaseImage).HasMaxLength(200);
        builder.Property(e => e.Revision).HasMaxLength(64);
        builder.Property(e => e.EnvVars).HasJsonConversion();
        builder.Property(e => e.SecretEnvVars).HasJsonConversion();
        builder.Property(e => e.Repos).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
    }
}
