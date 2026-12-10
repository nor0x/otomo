using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Persistence.Configurations;

/// <summary>Shared mapping for <see cref="WorkspaceEntity"/> types: table name, key, workspace foreign key.</summary>
public abstract class WorkspaceEntityConfiguration<T>(string table) : IEntityTypeConfiguration<T>
    where T : WorkspaceEntity
{
    public void Configure(EntityTypeBuilder<T> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable(table);
        builder.HasKey(e => e.Id);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(e => e.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        if (typeof(IConcurrencyStamped).IsAssignableFrom(typeof(T)))
        {
            builder.Property(nameof(IConcurrencyStamped.ConcurrencyStamp)).IsConcurrencyToken();
        }
        ConfigureEntity(builder);
    }

    protected abstract void ConfigureEntity(EntityTypeBuilder<T> builder);
}
