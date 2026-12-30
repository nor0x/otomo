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
        builder.Property(e => e.Balance).HasJsonConversion();
    }
}

public sealed class CliAccountConfiguration() : WorkspaceEntityConfiguration<CliAccount>("cli_accounts")
{
    protected override void ConfigureEntity(EntityTypeBuilder<CliAccount> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.VolumeName).HasMaxLength(128);
        builder.Property(e => e.CliVersion).HasMaxLength(50);
        builder.Property(e => e.PreviousCliVersion).HasMaxLength(50);
        builder.Property(e => e.PinnedCliVersion).HasMaxLength(50);
        builder.Property(e => e.FailedCliVersion).HasMaxLength(50);
        builder.Property(e => e.LastUpdateError).HasMaxLength(500);
        builder.Property(e => e.Plan).HasMaxLength(100);
        builder.Property(e => e.LastCheckError).HasMaxLength(500);
        builder.Property(e => e.Limits).HasJsonConversion();
        builder.Property(e => e.WarnedWindows).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
        // At most one default account per CLI (spec 28 §4); the filter is the same SQL on SQLite and PostgreSQL.
        builder.HasIndex(e => new { e.WorkspaceId, e.Cli }, "ix_cli_accounts_workspace_id_cli_default").IsUnique().HasFilter("is_default");
        builder.HasIndex(e => new { e.WorkspaceId, e.Cli });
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
