using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core.Entities;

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
