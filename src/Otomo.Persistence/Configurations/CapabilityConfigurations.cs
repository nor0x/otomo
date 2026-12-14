using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class SkillConfiguration() : WorkspaceEntityConfiguration<Skill>("skills")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Skill> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(64);
        builder.Property(e => e.Description).HasMaxLength(1024);
        builder.Property(e => e.ContentHash).HasMaxLength(64);
        builder.Property(e => e.Manifest).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
    }
}

public sealed class McpServerConfiguration() : WorkspaceEntityConfiguration<McpServer>("mcp_servers")
{
    protected override void ConfigureEntity(EntityTypeBuilder<McpServer> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(64);
        builder.Property(e => e.Command).HasMaxLength(500);
        builder.Property(e => e.Url).HasMaxLength(500);
        builder.Property(e => e.Args).HasJsonConversion();
        builder.Property(e => e.Env).HasJsonConversion();
        builder.Property(e => e.SecretEnv).HasJsonConversion();
        builder.Property(e => e.Headers).HasJsonConversion();
        builder.Property(e => e.SecretHeaders).HasJsonConversion();
        builder.Property(e => e.ToolCache).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
    }
}

public sealed class KnowledgeBaseConfiguration() : WorkspaceEntityConfiguration<KnowledgeBase>("knowledge_bases")
{
    protected override void ConfigureEntity(EntityTypeBuilder<KnowledgeBase> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.Property(e => e.EmbeddingModel).HasJsonConversion();
        builder.Property(e => e.PendingEmbeddingModel).HasJsonConversion();
        builder.Property(e => e.Chunking).HasJsonConversion();
        builder.Property(e => e.GraphExtraction).HasJsonConversion();
    }
}

public sealed class KnowledgeDocumentConfiguration() : WorkspaceEntityConfiguration<KnowledgeDocument>("knowledge_documents")
{
    protected override void ConfigureEntity(EntityTypeBuilder<KnowledgeDocument> builder)
    {
        builder.Property(e => e.Title).HasMaxLength(300);
        builder.Property(e => e.SourceUri).HasMaxLength(2000);
        builder.Property(e => e.ContentHash).HasMaxLength(64);
        builder.HasIndex(e => new { e.KnowledgeBaseId, e.ContentHash }).IsUnique();
        builder.HasOne<KnowledgeBase>().WithMany().HasForeignKey(e => e.KnowledgeBaseId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class OutputTypeConfiguration() : WorkspaceEntityConfiguration<OutputType>("output_types")
{
    protected override void ConfigureEntity(EntityTypeBuilder<OutputType> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.Property(e => e.Validation).HasJsonConversion();
    }
}
