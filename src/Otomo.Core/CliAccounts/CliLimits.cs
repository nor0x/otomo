using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Otomo.Core.Entities;

namespace Otomo.Core.CliAccounts;

/// <summary>
/// Plan limits of CLI accounts (spec 28 §4.2, §6.7): parsers for what the CLIs report, the merge of reports into an
/// account's snapshot, and its presentation. Every input is CLI output, untrusted (D16): unknown fields are ignored,
/// numbers are clamped and strings bounded.
/// </summary>
public static partial class CliLimits
{
    /// <summary>A window at or above this share counts as <see cref="LimitState.Warning"/> when the CLI reports no state.</summary>
    public const double WarningPercent = 80;

    public const int MaxWindows = 12;

    private const int MaxKeyLength = 64;

    // ---- keys and labels ----------------------------------------------------------------------------------------------

    /// <summary><c>five_hour</c> and <c>seven_day</c> for the usual lengths, else <c>window_&lt;minutes&gt;m</c>.</summary>
    public static string KeyFor(int minutes) => minutes switch
    {
        300 => "five_hour",
        10080 => "seven_day",
        _ => $"window_{minutes.ToString(CultureInfo.InvariantCulture)}m",
    };

    /// <summary>"5-hour", "Weekly", "Weekly · Opus", or a label made from an unknown key.</summary>
    public static string LabelFor(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key == "five_hour")
        {
            return "5-hour";
        }
        if (key == "seven_day")
        {
            return "Weekly";
        }
        if (key.StartsWith("seven_day_", StringComparison.Ordinal))
        {
            return "Weekly · " + Title(key["seven_day_".Length..]);
        }
        if (WindowKey().Match(key) is { Success: true } m && int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var minutes))
        {
            return minutes % 1440 == 0 ? $"{minutes / 1440}-day" : minutes % 60 == 0 ? $"{minutes / 60}-hour" : $"{minutes}-minute";
        }
        return Title(key);
    }

    private static int DurationFor(string key) => key switch
    {
        "five_hour" => 300,
        _ when key.StartsWith("seven_day", StringComparison.Ordinal) => 10080,
        _ when WindowKey().Match(key) is { Success: true } m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
        _ => 0,
    };

    private static string Title(string key)
    {
        var words = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? "Limit" : string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    private static string KeyPart(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray();
        var key = string.Join('_', new string(chars).Split('_', StringSplitOptions.RemoveEmptyEntries));
        return key.Length > MaxKeyLength ? key[..MaxKeyLength] : key;
    }

    public static LimitState StateOf(double? usedPercent) => usedPercent switch
    {
        >= 100 => LimitState.Reached,
        >= WarningPercent => LimitState.Warning,
        _ => LimitState.Ok,
    };

    private static double Clamp(double percent) => Math.Round(Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100), 1);

    // ---- Claude Code ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The text of <c>claude -p /usage</c>: <c>Current session: 21% used · … · resets Dec 20, 11:40pm (UTC)</c>,
    /// <c>Current week (all models): …</c> and <c>Current week (&lt;model&gt;): …</c>. Reset times without a year get the
    /// next occurrence after <paramref name="observedAt"/>; a time zone in parentheses is used when the server knows it,
    /// else UTC (the account sandbox runs with <c>TZ=UTC</c>).
    /// </summary>
    public static CliLimitSnapshot ParseClaudeUsage(string text, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(text);
        var windows = new List<LimitWindow>();
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            var match = UsageLine().Match(line.Length > 500 ? line[..500] : line);
            if (!match.Success || windows.Count >= MaxWindows)
            {
                continue;
            }
            var subject = match.Groups["subject"].Value.Trim();
            string key;
            if (subject.Equals("Current session", StringComparison.OrdinalIgnoreCase))
            {
                key = "five_hour";
            }
            else if (WeekSubject().Match(subject) is { Success: true } week)
            {
                var scope = week.Groups["scope"].Value;
                key = scope.Length == 0 || scope.Equals("all models", StringComparison.OrdinalIgnoreCase) ? "seven_day" : "seven_day_" + KeyPart(scope);
            }
            else
            {
                key = KeyPart(subject);
            }
            if (key.Length == 0 || windows.Any(w => w.Key == key))
            {
                continue;
            }
            var percent = Clamp(double.Parse(match.Groups["percent"].Value, CultureInfo.InvariantCulture));
            var resets = match.Groups["resets"].Success ? ParseReset(match.Groups["resets"].Value, match.Groups["zone"].Value, observedAt) : null;
            windows.Add(new LimitWindow
            {
                Key = key,
                Label = LabelFor(key),
                DurationMinutes = DurationFor(key),
                UsedPercent = percent,
                ResetsAt = resets,
                State = StateOf(percent),
                ObservedAt = observedAt,
                Source = LimitSource.Check,
            });
        }
        return Snapshot(windows, observedAt, LimitSource.Check);
    }

    private static DateTimeOffset? ParseReset(string text, string zone, DateTimeOffset observedAt)
    {
        var match = ResetText().Match(text.Trim());
        if (!match.Success)
        {
            return null;
        }
        var tz = TimeZoneInfo.Utc;
        if (zone.Length > 0 && !zone.Equals("UTC", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                tz = TimeZoneInfo.Utc;
            }
        }
        var hour = int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups["minute"].Success ? int.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        if (hour is < 1 or > 12 || minute > 59)
        {
            return null;
        }
        hour = hour % 12 + (match.Groups["ampm"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        var local = TimeZoneInfo.ConvertTime(observedAt, tz);
        DateTimeOffset Build(int year, int month, int day)
        {
            var wall = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(wall, tz.GetUtcOffset(wall)).ToUniversalTime();
        }
        if (match.Groups["month"].Success)
        {
            if (!DateTime.TryParseExact(match.Groups["month"].Value, "MMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthDate))
            {
                return null;
            }
            var day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
            if (day > DateTime.DaysInMonth(local.Year + 1, monthDate.Month) || day < 1)
            {
                return null;
            }
            // The next occurrence: a date more than a day in the past belongs to next year.
            for (var year = local.Year; year <= local.Year + 1; year++)
            {
                if (day <= DateTime.DaysInMonth(year, monthDate.Month) && Build(year, monthDate.Month, day) is var candidate && candidate >= observedAt.AddDays(-1))
                {
                    return candidate;
                }
            }
            return null;
        }
        var today = Build(local.Year, local.Month, local.Day);
        return today >= observedAt ? today : today.AddDays(1);
    }

    /// <summary>
    /// <c>rate_limit_info</c> of a stream-JSON <c>rate_limit_event</c>: every window of <c>unifiedWindows</c>
    /// (<c>utilization</c> 0–1, <c>resetsAt</c> Unix seconds, <c>status</c>), or the top-level fields as one window.
    /// </summary>
    public static IReadOnlyList<LimitWindow> FromClaudeRateLimitInfo(JsonElement info, DateTimeOffset observedAt)
    {
        var windows = new List<LimitWindow>();
        if (info.ValueKind != JsonValueKind.Object)
        {
            return windows;
        }
        if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
        {
            foreach (var window in unified.EnumerateObject().Take(MaxWindows))
            {
                if (ClaudeWindow(KeyPart(window.Name), window.Value, observedAt) is { } w)
                {
                    windows.Add(w);
                }
            }
        }
        else if (Text(info, "rateLimitType") is { } type && ClaudeWindow(KeyPart(type), info, observedAt) is { } single)
        {
            windows.Add(single);
        }
        return windows;
    }

    private static LimitWindow? ClaudeWindow(string key, JsonElement value, DateTimeOffset observedAt)
    {
        if (key.Length == 0 || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        double? percent = Number(value, "utilization") is { } utilization ? Clamp(utilization * 100) : null;
        var state = Text(value, "status") switch
        {
            "rejected" => LimitState.Reached,
            "allowed_warning" => LimitState.Warning,
            "allowed" => percent >= 100 ? LimitState.Reached : LimitState.Ok,
            _ => StateOf(percent),
        };
        return new LimitWindow
        {
            Key = key,
            Label = LabelFor(key),
            DurationMinutes = DurationFor(key),
            UsedPercent = percent,
            ResetsAt = Unix(value, "resetsAt"),
            State = state,
            ObservedAt = observedAt,
            Source = LimitSource.Run,
        };
    }

    // ---- Codex ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Codex's rate limits: <c>primary</c> and <c>secondary</c> with <c>usedPercent</c>, <c>windowDurationMins</c>,
    /// <c>resetsAt</c> (app-server) or <c>used_percent</c>, <c>window_minutes</c>, <c>resets_at</c> (session log).
    /// </summary>
    public static IReadOnlyList<LimitWindow> FromCodexRateLimits(JsonElement limits, DateTimeOffset observedAt, LimitSource source)
    {
        var windows = new List<LimitWindow>();
        if (limits.ValueKind != JsonValueKind.Object)
        {
            return windows;
        }
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var minutes = (int)Math.Clamp(Number(window, "windowDurationMins") ?? Number(window, "window_minutes") ?? 0, 0, 525_600);
            if (minutes == 0)
            {
                continue;
            }
            var key = KeyFor(minutes);
            if (windows.Any(w => w.Key == key))
            {
                continue;
            }
            double? percent = (Number(window, "usedPercent") ?? Number(window, "used_percent")) is { } used ? Clamp(used) : null;
            windows.Add(new LimitWindow
            {
                Key = key,
                Label = LabelFor(key),
                DurationMinutes = minutes,
                UsedPercent = percent,
                ResetsAt = Unix(window, "resetsAt") ?? Unix(window, "resets_at"),
                State = StateOf(percent),
                ObservedAt = observedAt,
                Source = source,
            });
        }
        return windows;
    }

    /// <summary>
    /// The rate limits of the last <c>token_count</c> event in the tail of a Codex session log (a rollout file); null when
    /// it holds none. Lines are JSON objects; a cut first line is skipped.
    /// </summary>
    public static IReadOnlyList<LimitWindow>? FromCodexRollout(string tail, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(tail);
        foreach (var line in tail.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            if (!line.Contains("\"token_count\"", StringComparison.Ordinal) || !line.Contains("rate_limits", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                    && Text(payload, "type") == "token_count" && payload.TryGetProperty("rate_limits", out var limits))
                {
                    var observed = Text(root, "timestamp") is { } stamp && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                        && at <= observedAt ? at : observedAt;
                    return FromCodexRateLimits(limits, observed, LimitSource.Run);
                }
            }
            catch (JsonException)
            {
                // A cut or broken line: look further back.
            }
        }
        return null;
    }

    // ---- snapshots ----------------------------------------------------------------------------------------------------

    public static CliLimitSnapshot Snapshot(IReadOnlyList<LimitWindow> windows, DateTimeOffset observedAt, LimitSource source, string? note = null) => new()
    {
        ObservedAt = observedAt,
        Source = source,
        State = Worst(windows),
        Windows = [.. windows.Take(MaxWindows)],
        Note = note is { Length: > 200 } ? note[..200] : note,
    };

    private static LimitState Worst(IEnumerable<LimitWindow> windows) =>
        windows.Select(w => w.State).DefaultIfEmpty(LimitState.Ok).Max();

    /// <summary>
    /// Merges reported windows into <paramref name="current"/> window by window: a report replaces a window only when it
    /// was observed later, so replaying the same report changes nothing (spec 28 §6.7).
    /// </summary>
    public static CliLimitSnapshot Merge(CliLimitSnapshot? current, IReadOnlyList<LimitWindow> reported, LimitSource source, string? note = null)
    {
        ArgumentNullException.ThrowIfNull(reported);
        var byKey = (current?.Windows ?? []).ToDictionary(w => w.Key, StringComparer.Ordinal);
        foreach (var window in reported)
        {
            if (!byKey.TryGetValue(window.Key, out var existing) || window.ObservedAt > existing.ObservedAt)
            {
                byKey[window.Key] = window;
            }
        }
        var windows = byKey.Values.OrderBy(w => w.DurationMinutes == 0 ? int.MaxValue : w.DurationMinutes).ThenBy(w => w.Key, StringComparer.Ordinal).Take(MaxWindows).ToList();
        var observed = windows.Count == 0 ? current?.ObservedAt ?? DateTimeOffset.MinValue : windows.Max(w => w.ObservedAt);
        var newest = current is null || observed > current.ObservedAt;
        return new CliLimitSnapshot
        {
            ObservedAt = newest ? observed : current!.ObservedAt,
            Source = newest ? source : current!.Source,
            State = Worst(windows),
            Windows = windows,
            Note = note ?? current?.Note,
        };
    }

    /// <summary>
    /// The snapshot as of <paramref name="now"/>: a window whose reset passed shows as reset (0 %, <c>Ok</c>) until a new
    /// report arrives.
    /// </summary>
    public static CliLimitSnapshot? Present(CliLimitSnapshot? snapshot, DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return null;
        }
        var windows = snapshot.Windows
            .Select(w => w.ResetsAt is { } resets && resets <= now ? w with { UsedPercent = 0, State = LimitState.Ok } : w)
            .ToList();
        return snapshot with { Windows = windows, State = Worst(windows) };
    }

    // ---- JSON helpers -----------------------------------------------------------------------------------------------

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 200 } text ? text : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private static DateTimeOffset? Unix(JsonElement element, string name) =>
        Number(element, name) is { } seconds && seconds is > 0 and < 32_503_680_000 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;

    [GeneratedRegex(@"^(?<subject>[^:]{1,80}):\s*(?<percent>\d{1,3}(?:\.\d+)?)%\s*used(?:.*?\bresets\s+(?<resets>[^()]+?)\s*(?:\((?<zone>[^)]{1,64})\))?)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UsageLine();

    [GeneratedRegex(@"^Current week(?:\s*\((?<scope>[^)]{1,40})\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex WeekSubject();

    [GeneratedRegex(@"^(?:(?<month>[A-Za-z]{3})[a-z]*\s+(?<day>\d{1,2}),?\s+(?:at\s+)?)?(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<ampm>am|pm)$", RegexOptions.IgnoreCase)]
    private static partial Regex ResetText();

    [GeneratedRegex(@"^window_(\d{1,6})m$")]
    private static partial Regex WindowKey();
}
