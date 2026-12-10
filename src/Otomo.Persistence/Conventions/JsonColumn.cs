using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Otomo.Core;

namespace Otomo.Persistence.Conventions;

/// <summary>
/// Stores a value as JSON text (System.Text.Json, <see cref="OtomoJson.Options"/>): <c>TEXT</c> on SQLite,
/// <c>jsonb</c> on PostgreSQL. v1 never queries inside JSON (spec 02 §4.1).
/// </summary>
public static class JsonColumn
{
    /// <summary>Annotation marking JSON columns, so the provider-specific column type can be applied later.</summary>
    public const string Annotation = "Otomo:Json";

    public static PropertyBuilder<T> HasJsonConversion<T>(this PropertyBuilder<T> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        property.HasConversion(new JsonValueConverter<T>(), new JsonValueComparer<T>());
        property.HasAnnotation(Annotation, true);
        return property;
    }
}

public sealed class JsonValueConverter<T>() : ValueConverter<T, string>(
    v => JsonSerializer.Serialize(v, OtomoJson.Options),
    s => JsonSerializer.Deserialize<T>(s, OtomoJson.Options)!);

/// <summary>Compares by serialized JSON so changes inside collections and records are detected.</summary>
public sealed class JsonValueComparer<T>() : ValueComparer<T>(
    (a, b) => JsonSerializer.Serialize(a, OtomoJson.Options) == JsonSerializer.Serialize(b, OtomoJson.Options),
    v => JsonSerializer.Serialize(v, OtomoJson.Options).GetHashCode(StringComparison.Ordinal),
    v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, OtomoJson.Options), OtomoJson.Options)!);

/// <summary>Raw JSON values (<see cref="JsonElement"/>): an undefined element is stored as <c>null</c>.</summary>
public sealed class JsonElementConverter() : ValueConverter<JsonElement, string>(
    v => v.ValueKind == JsonValueKind.Undefined ? "null" : v.GetRawText(),
    s => Parse(s))
{
    private static JsonElement Parse(string s)
    {
        using var document = JsonDocument.Parse(s);
        return document.RootElement.Clone();
    }
}

public sealed class JsonElementComparer() : ValueComparer<JsonElement>(
    (a, b) => Raw(a) == Raw(b),
    v => Raw(v).GetHashCode(StringComparison.Ordinal),
    v => v.ValueKind == JsonValueKind.Undefined ? v : v.Clone())
{
    private static string Raw(JsonElement v) => v.ValueKind == JsonValueKind.Undefined ? "null" : v.GetRawText();
}
