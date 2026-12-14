using Cronos;
using Otomo.Core;

namespace Otomo.Runtime.Jobs;

/// <summary>
/// Cron expressions of job triggers (spec 16 §6.1): Cronos, five fields (no seconds), evaluated in an IANA time zone, so
/// occurrences follow daylight saving time.
/// </summary>
public static class CronSchedule
{
    public const int MaxExpressionLength = 100;

    /// <summary>Parses a five-field expression, or throws <c>400 invalid_cron</c>.</summary>
    public static CronExpression Parse(string? expression)
    {
        var text = (expression ?? "").Trim();
        if (text.Length == 0 || text.Length > MaxExpressionLength)
        {
            throw OtomoException.Validation("invalid_cron", $"A cron expression is required and has at most {MaxExpressionLength} characters.");
        }
        if (!CronExpression.TryParse(text, CronFormat.Standard, out var cron))
        {
            throw OtomoException.Validation("invalid_cron", "The cron expression is not valid. Use five fields: minute hour day-of-month month day-of-week.");
        }
        return cron;
    }

    /// <summary>
    /// The zone a trigger runs in: its own, else the workspace's, else the server's (spec 02: the workspace's time zone
    /// defaults to the server's). Throws <c>400 invalid_time_zone</c> for an unknown own zone.
    /// </summary>
    public static TimeZoneInfo Zone(string? triggerZone, string? workspaceZone, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        if (!string.IsNullOrWhiteSpace(triggerZone))
        {
            return FindZone(triggerZone) ?? throw OtomoException.Validation("invalid_time_zone", $"The time zone '{triggerZone}' is not known. Use an IANA name such as Europe/Berlin.");
        }
        return WorkspaceZone(workspaceZone, time);
    }

    /// <summary>The workspace's zone; an empty or unknown setting means the server's.</summary>
    public static TimeZoneInfo WorkspaceZone(string? workspaceZone, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        return !string.IsNullOrWhiteSpace(workspaceZone) && FindZone(workspaceZone) is { } zone ? zone : time.LocalTimeZone;
    }

    /// <summary>A zone by IANA name (Windows names work too, through ICU); null when unknown.</summary>
    public static TimeZoneInfo? FindZone(string name) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(name.Trim(), out var zone) ? zone : null;

    /// <summary>The first occurrence strictly after <paramref name="after"/>, or null if there is none.</summary>
    public static DateTimeOffset? Next(CronExpression cron, TimeZoneInfo zone, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(cron);
        return cron.GetNextOccurrence(after.ToUniversalTime(), zone, inclusive: false)?.ToUniversalTime();
    }

    /// <summary>The latest occurrence at or before <paramref name="atOrBefore"/>, or null.</summary>
    public static DateTimeOffset? Previous(CronExpression cron, TimeZoneInfo zone, DateTimeOffset atOrBefore)
    {
        ArgumentNullException.ThrowIfNull(cron);
        return cron.GetPreviousOccurrence(atOrBefore.ToUniversalTime(), zone, inclusive: true)?.ToUniversalTime();
    }

    /// <summary>Up to <paramref name="count"/> occurrences after <paramref name="after"/>, in UTC.</summary>
    public static IReadOnlyList<DateTimeOffset> NextOccurrences(CronExpression cron, TimeZoneInfo zone, DateTimeOffset after, int count)
    {
        var result = new List<DateTimeOffset>(count);
        var from = after;
        while (result.Count < count && Next(cron, zone, from) is { } next)
        {
            result.Add(next);
            from = next;
        }
        return result;
    }

    /// <summary>The occurrence key of a cron occurrence: its UTC instant in ISO 8601 (spec 16 §6.1).</summary>
    public static string OccurrenceKey(DateTimeOffset occurrence) =>
        occurrence.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
