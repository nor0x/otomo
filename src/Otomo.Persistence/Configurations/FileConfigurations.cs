using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class FileObjectConfiguration() : WorkspaceEntityConfiguration<FileObject>("files")
{
    protected override void ConfigureEntity(EntityTypeBuilder<FileObject> builder)
    {
        builder.Property(e => e.BlobHash).HasMaxLength(64);
        builder.Property(e => e.FileName).HasMaxLength(255);
        builder.Property(e => e.MimeType).HasMaxLength(127);
        builder.HasIndex(e => e.BlobHash);
    }
}

public sealed class ArtifactConfiguration() : WorkspaceEntityConfiguration<Artifact>("artifacts")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Artifact> builder)
    {
        builder.Property(e => e.Title).HasMaxLength(200);
        builder.HasIndex(e => new { e.WorkspaceId, e.AgentId, e.CreatedAt });
        // The gallery and the chat panel list newest first (spec 14 §5.5).
        builder.HasIndex(e => new { e.WorkspaceId, e.UpdatedAt });
        builder.HasIndex(e => new { e.WorkspaceId, e.ThreadId, e.UpdatedAt });
    }
}

public sealed class ArtifactVersionConfiguration : IEntityTypeConfiguration<ArtifactVersion>
{
    public void Configure(EntityTypeBuilder<ArtifactVersion> builder)
    {
        builder.ToTable("artifact_versions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Files).HasJsonConversion();
        builder.Property(e => e.EntryPath).HasMaxLength(500);
        builder.HasIndex(e => new { e.ArtifactId, e.Number }).IsUnique();
        builder.HasOne<Artifact>().WithMany().HasForeignKey(e => e.ArtifactId).OnDelete(DeleteBehavior.Cascade);
    }
}
