using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class WorkspaceConfiguration : IEntityTypeConfiguration<Workspace>
{
    public void Configure(EntityTypeBuilder<Workspace> builder)
    {
        builder.ToTable("workspaces");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.Slug).HasMaxLength(64);
        builder.HasIndex(e => e.Slug).IsUnique();
        builder.Property(e => e.Settings).HasJsonConversion();
        builder.Property(e => e.ConcurrencyStamp).IsConcurrencyToken();
    }
}

public sealed class WorkspaceMemberConfiguration : IEntityTypeConfiguration<WorkspaceMember>
{
    public void Configure(EntityTypeBuilder<WorkspaceMember> builder)
    {
        builder.ToTable("workspace_members");
        builder.HasKey(e => new { e.WorkspaceId, e.UserId });
        builder.HasOne<Workspace>().WithMany().HasForeignKey(e => e.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class DeviceConfiguration() : WorkspaceEntityConfiguration<Device>("devices")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Device> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(100);
        builder.Property(e => e.TokenHash).HasMaxLength(128);
        builder.HasIndex(e => e.TokenHash).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserPreferenceConfiguration() : WorkspaceEntityConfiguration<UserPreference>("user_preferences")
{
    protected override void ConfigureEntity(EntityTypeBuilder<UserPreference> builder)
    {
        builder.Property(e => e.Key).HasMaxLength(64);
        builder.HasIndex(e => new { e.WorkspaceId, e.UserId, e.Key }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
