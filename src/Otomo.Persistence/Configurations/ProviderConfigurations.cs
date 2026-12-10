using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class ProviderConnectionConfiguration() : WorkspaceEntityConfiguration<ProviderConnection>("provider_connections")
{
    protected override void ConfigureEntity(EntityTypeBuilder<ProviderConnection> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.BaseUrl).HasMaxLength(500);
        builder.Property(e => e.ExtraHeaders).HasJsonConversion();
    }
}

public sealed class ModelInfoConfiguration : IEntityTypeConfiguration<ModelInfo>
{
    public void Configure(EntityTypeBuilder<ModelInfo> builder)
    {
        builder.ToTable("model_infos");
        builder.HasKey(e => new { e.ConnectionId, e.ModelId });
        builder.Property(e => e.ModelId).HasMaxLength(200);
        builder.Property(e => e.DisplayName).HasMaxLength(200);
        builder.HasOne<ProviderConnection>().WithMany().HasForeignKey(e => e.ConnectionId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SecretConfiguration() : WorkspaceEntityConfiguration<Secret>("secrets")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Secret> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.Property(e => e.Hint).HasMaxLength(8);
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
    }
}
