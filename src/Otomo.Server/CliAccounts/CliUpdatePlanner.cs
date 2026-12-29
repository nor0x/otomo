using System.Globalization;
using Otomo.Core;
using Otomo.ExternalHarness;
using Otomo.Server.Updates;

namespace Otomo.Server.CliAccounts;

/// <summary>One occurrence of the daily update window, in UTC.</summary>
public sealed record CliUpdateWindowSpan(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset instant) => instant >= Start && instant < End;
}

/// <summary>
/// What automatic CLI updates decide (spec 28 §6.13): when the update window is, and which version an account's policy
/// wants. Pure; the update task (<see cref="CliUpdateTaskDefinition"/>) acts on it.
/// </summary>
public static class CliUpdatePlanner
{
    public const int MaxWindowHours = 24;

    /// <summary>Whether <paramref name="window"/> is valid: <c>HH:mm</c> and 1–24 hours.</summary>
    public static bool IsValid(CliUpdateWindow window) =>
        window is not null && TryParseStart(window.Start, out _) && window.Hours is >= 1 and <= MaxWindowHours;

    /// <summary>
    /// The window that contains <paramref name="now"/>, or else the next one, in <paramref name="zone"/>. The start is a
    /// local time each day (DST-correct); a start that does not exist on a day (skipped by DST) moves to the next valid time.
    /// </summary>
    public static CliUpdateWindowSpan Current(CliUpdateWindow window, TimeZoneInfo zone, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zone);
        var start = TryParseStart(window.Start, out var time) ? time : new TimeOnly(3, 0);
        var hours = Math.Clamp(window.Hours, 1, MaxWindowHours);
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        // Yesterday's window may still be open (it can run past midnight); otherwise today's or tomorrow's is next.
        for (var day = -1; day <= 1; day++)
        {
            var begin = Instant(localToday.AddDays(day), start, zone);
            var span = new CliUpdateWindowSpan(begin, begin.AddHours(hours));
            if (now < span.End)
            {
                return span;
            }
        }
        var later = Instant(localToday.AddDays(2), start, zone);
        return new CliUpdateWindowSpan(later, later.AddHours(hours));
    }

    /// <summary>
    /// The version the policy wants installed, or null when nothing should change. Automatic policies never go back to an
    /// older version and never install into an account without a CLI (the first install comes with the sign-in); a version
    /// that failed before is skipped until a newer one is the target. A pin is applied in both directions.
    /// </summary>
    public static string? Target(CliUpdatePolicy policy, string? pinned, string? installed, string? latest, CliVersionRange? tested, string? failed)
    {
        if (CliVersions.Parse(installed) is not { } current)
        {
            return null;
        }
        SemanticVersion? target = policy switch
        {
            CliUpdatePolicy.Pinned => SemanticVersion.TryParse(pinned) is { } pin && pin != current ? pin : null,
            CliUpdatePolicy.Automatic => Newer(SemanticVersion.TryParse(latest), current),
            CliUpdatePolicy.AutomaticTested => Newer(Capped(SemanticVersion.TryParse(latest), SemanticVersion.TryParse(tested?.Max)), current),
            _ => null,
        };
        if (target is null || (policy != CliUpdatePolicy.Pinned && SemanticVersion.TryParse(failed) is { } bad && target <= bad))
        {
            return null;
        }
        return target.ToString();
    }

    private static SemanticVersion? Newer(SemanticVersion? candidate, SemanticVersion current) => candidate is not null && candidate > current ? candidate : null;

    /// <summary>The latest release, but at most the tested maximum (no latest known: nothing).</summary>
    private static SemanticVersion? Capped(SemanticVersion? latest, SemanticVersion? max) =>
        latest is null ? null : max is not null && latest > max ? max : latest;

    private static bool TryParseStart(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static DateTimeOffset Instant(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}
