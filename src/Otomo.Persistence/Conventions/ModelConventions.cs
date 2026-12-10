using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Otomo.Core;

namespace Otomo.Persistence.Conventions;

internal static class ModelConventions
{
    /// <summary>Enums are stored as strings, max length 32 (spec 02 §4.1).</summary>
    public static void ApplyEnumsAsStrings(ModelBuilder builder)
    {
        foreach (var property in builder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (!type.IsEnum || property.GetValueConverter() is not null)
            {
                continue;
            }
            var converterType = typeof(EnumToStringConverter<>).MakeGenericType(type);
            property.SetValueConverter((ValueConverter)Activator.CreateInstance(converterType)!);
            property.SetMaxLength(32);
        }
    }

    /// <summary>JSON columns become <c>jsonb</c> on PostgreSQL.</summary>
    public static void ApplyJsonColumnTypes(ModelBuilder builder, bool isPostgres)
    {
        if (!isPostgres)
        {
            return;
        }
        foreach (var property in builder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            if (property.FindAnnotation(JsonColumn.Annotation) is not null || IsJsonElement(property.ClrType))
            {
                property.SetColumnType("jsonb");
            }
        }
    }

    private static bool IsJsonElement(Type type) =>
        (Nullable.GetUnderlyingType(type) ?? type) == typeof(System.Text.Json.JsonElement);

    /// <summary>Global query filter <c>WorkspaceId == context.CurrentWorkspaceId</c> on every <see cref="WorkspaceEntity"/>.</summary>
    public static void ApplyWorkspaceFilters(ModelBuilder builder, OtomoDbContext context)
    {
        var contextExpression = Expression.Constant(context);
        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            if (!typeof(WorkspaceEntity).IsAssignableFrom(entityType.ClrType) || entityType.BaseType is not null)
            {
                continue;
            }
            var parameter = Expression.Parameter(entityType.ClrType, "e");
            var body = Expression.Equal(
                Expression.Property(parameter, nameof(WorkspaceEntity.WorkspaceId)),
                Expression.Property(contextExpression, nameof(OtomoDbContext.CurrentWorkspaceId)));
            entityType.SetQueryFilter(Expression.Lambda(body, parameter));
        }
    }
}

/// <summary>
/// SQLite cannot compare or order <see cref="DateTimeOffset"/> values, so they are stored as UTC ticks there.
/// </summary>
internal sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
    v => v.UtcTicks,
    v => new DateTimeOffset(v, TimeSpan.Zero));

/// <summary>Keys the cached model by provider, so one process can use SQLite and PostgreSQL (tests).</summary>
internal sealed class ProviderModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), context.Database.ProviderName, designTime);
}
