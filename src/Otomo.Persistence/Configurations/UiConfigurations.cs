using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;
using Otomo.Persistence.Conventions;

namespace Otomo.Persistence.Configurations;

public sealed class SlashCommandConfiguration() : WorkspaceEntityConfiguration<SlashCommand>("slash_commands")
{
    protected override void ConfigureEntity(EntityTypeBuilder<SlashCommand> builder)
    {
        builder.Property(e => e.Name).HasMaxLength(32);
        builder.Property(e => e.Description).HasMaxLength(500);
        builder.HasIndex(e => new { e.WorkspaceId, e.Name }).IsUnique();
    }
}

public sealed class NotificationConfiguration() : WorkspaceEntityConfiguration<Notification>("notifications")
{
    protected override void ConfigureEntity(EntityTypeBuilder<Notification> builder)
    {
        builder.Property(e => e.Title).HasMaxLength(200);
        builder.Property(e => e.Body).HasMaxLength(2000);
        builder.Property(e => e.Route).HasMaxLength(500);
        builder.HasIndex(e => new { e.UserId, e.ReadAt, e.CreatedAt });
    }
}

public sealed class PushSubscriptionConfiguration() : WorkspaceEntityConfiguration<PushSubscription>("push_subscriptions")
{
    protected override void ConfigureEntity(EntityTypeBuilder<PushSubscription> builder)
    {
        builder.Property(e => e.Endpoint).HasMaxLength(2000);
        builder.Property(e => e.P256dh).HasMaxLength(200);
        builder.Property(e => e.Auth).HasMaxLength(200);
        builder.Property(e => e.NativeToken).HasMaxLength(500);
    }
}

public sealed class HomePackConfiguration() : WorkspaceEntityConfiguration<HomePack>("home_packs")
{
    protected override void ConfigureEntity(EntityTypeBuilder<HomePack> builder)
    {
        builder.Property(e => e.Key).HasMaxLength(81);
        builder.Property(e => e.Title).HasMaxLength(100);
        builder.Property(e => e.Author).HasMaxLength(100);
        builder.Property(e => e.Version).HasMaxLength(64);
        builder.Property(e => e.Source).HasJsonConversion();
        builder.HasIndex(e => new { e.WorkspaceId, e.Key }).IsUnique();
    }
}

public sealed class HomePackVersionConfiguration : IEntityTypeConfiguration<HomePackVersion>
{
    public void Configure(EntityTypeBuilder<HomePackVersion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("home_pack_versions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Files).HasJsonConversion();
        builder.Property(e => e.ChangeNote).HasMaxLength(500);
        builder.HasIndex(e => new { e.PackId, e.Number }).IsUnique();
        builder.HasOne<HomePack>().WithMany().HasForeignKey(e => e.PackId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class HomeBlockStorageConfiguration() : WorkspaceEntityConfiguration<HomeBlockStorage>("home_block_storage")
{
    protected override void ConfigureEntity(EntityTypeBuilder<HomeBlockStorage> builder)
    {
        builder.Property(e => e.Instance).HasMaxLength(HomeBlockStorageLimits.MaxInstanceLength);
        builder.HasIndex(e => new { e.WorkspaceId, e.UserId, e.Instance }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
