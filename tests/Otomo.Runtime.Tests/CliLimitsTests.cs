using System.Text.Json;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>Spec 28 CA-07: the limit parsers on CA-01's fixtures, and how snapshots merge and age.</summary>
public sealed class CliLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Shortly after the fixtures were recorded (2026-12-20, 21:00 UTC).</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 21, 0, 0, TimeSpan.Zero);

    private static Task<string> FixtureAsync(string folder, string name) =>
        File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "tests", "fixtures", folder, name), Ct);

    private static LimitWindow Window(string key, double used, DateTimeOffset observed, DateTimeOffset? resets = null) => new()
    {
        Key = key,
        Label = CliLimits.LabelFor(key),
        DurationMinutes = 300,
        UsedPercent = used,
        ResetsAt = resets,
        State = CliLimits.StateOf(used),
        ObservedAt = observed,
        Source = LimitSource.Run,
    };

    [Fact]
    public async Task Claude_code_usage_text_gives_the_session_week_and_model_windows()
    {
        var snapshot = CliLimits.ParseClaudeUsage(await FixtureAsync("claude-code", "usage.txt"), Now);

        snapshot.Source.ShouldBe(LimitSource.Check);
        snapshot.Windows.Select(w => w.Key).ShouldBe(["five_hour", "seven_day", "seven_day_fable"]);
        var session = snapshot.Windows[0];
        session.Label.ShouldBe("5-hour");
        session.UsedPercent.ShouldBe(21);
        session.DurationMinutes.ShouldBe(300);
        // 11:40pm in Vienna (UTC+1 in December) on the same day.
        session.ResetsAt.ShouldBe(new DateTimeOffset(2026, 12, 20, 22, 40, 0, TimeSpan.Zero));
        snapshot.Windows[1].UsedPercent.ShouldBe(8);
        snapshot.Windows[1].ResetsAt.ShouldBe(new DateTimeOffset(2026, 12, 27, 7, 0, 0, TimeSpan.Zero));
        snapshot.Windows[2].Label.ShouldBe("Weekly · Fable");
        snapshot.State.ShouldBe(LimitState.Ok);
    }

    [Fact]
    public void A_reset_date_without_a_year_is_its_next_occurrence_in_utc_without_a_known_zone()
    {
        var snapshot = CliLimits.ParseClaudeUsage("Current week (all models): 95% used · resets Jan 2, 9am (UTC)", Now);
        var week = snapshot.Windows.ShouldHaveSingleItem();
        week.ResetsAt.ShouldBe(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero));
        week.State.ShouldBe(LimitState.Warning);
        snapshot.State.ShouldBe(LimitState.Warning);
    }

    [Fact]
    public async Task Claude_code_rate_limit_events_give_every_unified_window()
    {
        var lines = (await FixtureAsync("claude-code", "limits.jsonl")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var first = JsonDocument.Parse(lines.First(l => l.Contains("\"five_hour\"", StringComparison.Ordinal)));
        var windows = CliLimits.FromClaudeRateLimitInfo(first.RootElement.GetProperty("rate_limit_info"), Now);

        windows.Select(w => (w.Key, w.UsedPercent, w.State)).ShouldBe([("five_hour", 20d, LimitState.Ok), ("seven_day", 7d, LimitState.Ok)]);
        windows[0].ResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797806400));
        windows[0].Source.ShouldBe(LimitSource.Run);

        using var reached = JsonDocument.Parse((await FixtureAsync("claude-code", "limit-reached.jsonl")).Split('\n')[1]);
        CliLimits.FromClaudeRateLimitInfo(reached.RootElement.GetProperty("rate_limit_info"), Now)[0].State.ShouldBe(LimitState.Reached);
    }

    [Fact]
    public async Task Codex_app_server_and_session_log_give_primary_and_secondary_windows()
    {
        var answers = (await FixtureAsync("codex", "app-server-limits.jsonl")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var limits = JsonDocument.Parse(answers[2]);
        var checkedWindows = CliLimits.FromCodexRateLimits(limits.RootElement.GetProperty("result").GetProperty("rateLimits"), Now, LimitSource.Check);
        checkedWindows.Select(w => (w.Key, w.UsedPercent, w.DurationMinutes)).ShouldBe([("five_hour", 14d, 300), ("seven_day", 4d, 10080)]);
        checkedWindows[1].ResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1798354800));

        // The session log: the last token_count event wins, observed at its own timestamp.
        var fromRun = CliLimits.FromCodexRollout(await FixtureAsync("codex", "rollout.jsonl"), Now.AddMinutes(1)).ShouldNotBeNull();
        fromRun.Select(w => (w.Key, w.UsedPercent)).ShouldBe([("five_hour", 14d), ("seven_day", 4d)]);
        fromRun[0].ObservedAt.ShouldBe(new DateTimeOffset(2026, 12, 20, 21, 0, 9, TimeSpan.Zero));
        fromRun[0].Source.ShouldBe(LimitSource.Run);
        // A log timestamp after the read (a skewed clock) counts as observed at the read.
        CliLimits.FromCodexRollout(await FixtureAsync("codex", "rollout.jsonl"), Now).ShouldNotBeNull()[0].ObservedAt.ShouldBe(Now);

        // A cut first line and a log without limits.
        var tail = await FixtureAsync("codex", "rollout.jsonl");
        CliLimits.FromCodexRollout(tail[40..], Now).ShouldNotBeNull();
        CliLimits.FromCodexRollout("""{"type":"session_meta","payload":{}}""", Now).ShouldBeNull();
    }

    [Fact]
    public void Codex_windows_of_other_lengths_keep_their_length_in_the_key()
    {
        using var limits = JsonDocument.Parse("""{"primary":{"usedPercent":50,"windowDurationMins":60,"resetsAt":1797806400}}""");
        CliLimits.FromCodexRateLimits(limits.RootElement, Now, LimitSource.Check).ShouldHaveSingleItem().Key.ShouldBe("window_60m");
    }

    [Fact]
    public void Merging_keeps_the_newer_report_per_window_so_a_replay_changes_nothing()
    {
        var earlier = Now.AddMinutes(-10);
        var current = CliLimits.Snapshot([Window("five_hour", 40, Now), Window("seven_day", 10, earlier)], Now, LimitSource.Check);

        // An older report never replaces a newer window; a newer one does; other windows stay.
        var merged = CliLimits.Merge(current, [Window("five_hour", 20, earlier), Window("seven_day", 12, Now)], LimitSource.Run);
        merged.Windows.Single(w => w.Key == "five_hour").UsedPercent.ShouldBe(40);
        merged.Windows.Single(w => w.Key == "seven_day").UsedPercent.ShouldBe(12);

        // The same report again (a replayed phase): the snapshot stays the same.
        var replayed = CliLimits.Merge(merged, [Window("seven_day", 12, Now)], LimitSource.Run);
        replayed.Windows.ShouldBe(merged.Windows);
        replayed.ObservedAt.ShouldBe(merged.ObservedAt);
        replayed.State.ShouldBe(merged.State);

        // A new window joins.
        CliLimits.Merge(merged, [Window("seven_day_opus", 91, Now)], LimitSource.Run).State.ShouldBe(LimitState.Warning);
    }

    [Fact]
    public void A_window_whose_reset_passed_shows_as_reset()
    {
        var snapshot = CliLimits.Snapshot([Window("five_hour", 100, Now, resets: Now.AddHours(1))], Now, LimitSource.Run);
        snapshot.State.ShouldBe(LimitState.Reached);

        CliLimits.Present(snapshot, Now.AddMinutes(30))!.Windows[0].UsedPercent.ShouldBe(100);
        var later = CliLimits.Present(snapshot, Now.AddHours(2))!;
        later.Windows[0].UsedPercent.ShouldBe(0);
        later.Windows[0].State.ShouldBe(LimitState.Ok);
        later.State.ShouldBe(LimitState.Ok);
        CliLimits.Present(null, Now).ShouldBeNull();
    }
}
