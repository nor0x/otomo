using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Otomo.Core;

namespace Otomo.Server.Api;

/// <summary>A page of a list (spec 03 §5.2): <c>{ items, nextCursor }</c>.</summary>
public sealed record CursorPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Validated <c>limit</c> and decoded <c>cursor</c> query parameters.</summary>
public readonly record struct PageRequest(int Limit, Cursor? After)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static PageRequest From(int? limit, string? cursor)
    {
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            throw OtomoException.Validation("invalid_limit", $"limit must be between 1 and {MaxLimit}.");
        }
        return new PageRequest(size, cursor is null ? null : Cursor.Decode(cursor));
    }

    /// <summary>Builds the page from up to <c>Limit + 1</c> rows (the extra row only signals a next page).</summary>
    public CursorPage<TOut> ToPage<TRow, TOut>(IReadOnlyList<TRow> rows, Func<TRow, Cursor> cursorOf, Func<TRow, TOut> map)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(cursorOf);
        ArgumentNullException.ThrowIfNull(map);
        var items = rows.Take(Limit).ToList();
        var next = rows.Count > Limit ? cursorOf(items[^1]).Encode() : null;
        return new CursorPage<TOut>(items.Select(map).ToList(), next);
    }
}

/// <summary>Opaque cursor: base64url of <c>(sortKey, id)</c>.</summary>
public sealed record Cursor(long SortKey, Guid Id)
{
    public string Encode() =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{SortKey}|{Id:N}")));

    public static Cursor Decode(string value)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(value));
            var parts = text.Split('|');
            return new Cursor(long.Parse(parts[0], CultureInfo.InvariantCulture), Guid.ParseExact(parts[1], "N"));
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException)
        {
            throw OtomoException.Validation("invalid_cursor", "The cursor is not valid.");
        }
    }

    public static Cursor From(DateTimeOffset sortKey, Guid id) => new(sortKey.UtcTicks, id);
}
