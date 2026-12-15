using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary><see cref="AppLock"/>: the fresh-start and 5-minute rules, both clocks, prompts and the setting (spec 21 §6.6, D43).</summary>
public sealed class AppLockTests
{
    private readonly FakeAuthenticator _auth = new();
    private readonly FakePreferences _prefs = new();
    private readonly SplitTime _time = new();
    private readonly List<AppLockState> _changes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AppLock Lock(bool enabled = false)
    {
        if (enabled)
        {
            _prefs.Values[AppLock.EnabledKey] = "true";
        }
        var appLock = new AppLock(_auth, _prefs, _time, NullLogger<AppLock>.Instance);
        appLock.StateChanged += (_, state) => _changes.Add(state);
        return appLock;
    }

    private async Task<AppLock> Started(bool enabled = false)
    {
        var appLock = Lock(enabled);
        await appLock.InitializeAsync(Ct);
        if (appLock.State == AppLockState.Locked)
        {
            (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();
        }
        _changes.Clear();
        _auth.Prompts.Clear();
        return appLock;
    }

    [Fact]
    public async Task Before_the_fresh_start_decision_the_app_is_not_unlocked()
    {
        var appLock = Lock();

        appLock.State.ShouldBe(AppLockState.Background);
        appLock.OnBackground();
        (await appLock.OnForegroundAsync(Ct)).ShouldBeNull();
        appLock.State.ShouldBe(AppLockState.Background);
    }

    [Fact]
    public async Task A_fresh_start_is_open_without_the_setting()
    {
        var appLock = Lock();

        (await appLock.InitializeAsync(Ct)).ShouldBe(AppLockState.Unlocked);

        appLock.IsEnabled.ShouldBeFalse();
        _auth.Prompts.ShouldBeEmpty();
        _changes.ShouldBe([AppLockState.Unlocked]);
    }

    [Fact]
    public async Task A_fresh_start_locks_with_the_setting_until_the_user_passes_the_prompt()
    {
        var appLock = Lock(enabled: true);

        (await appLock.InitializeAsync(Ct)).ShouldBe(AppLockState.Locked);
        _auth.Answers.Enqueue(DeviceAuthenticationResult.Failed);
        (await appLock.UnlockAsync(automatic: true, Ct)).ShouldBeFalse();
        appLock.State.ShouldBe(AppLockState.Locked);
        (await appLock.UnlockAsync(automatic: true, Ct)).ShouldBeTrue();

        appLock.State.ShouldBe(AppLockState.Unlocked);
        _auth.Prompts.ShouldBe(["Unlock otomo", "Unlock otomo"]);
        _changes.ShouldBe([AppLockState.Locked, AppLockState.Unlocked]);
    }

    [Fact]
    public async Task A_device_without_a_credential_any_more_starts_open_and_the_setting_is_turned_off()
    {
        _auth.Available = false;
        var appLock = Lock(enabled: true);

        (await appLock.InitializeAsync(Ct)).ShouldBe(AppLockState.Unlocked);

        appLock.IsEnabled.ShouldBeFalse();
        _prefs.Values.ShouldNotContainKey(AppLock.EnabledKey);
    }

    [Fact]
    public async Task Under_five_minutes_in_the_background_opens_without_a_prompt_and_reports_the_time()
    {
        var appLock = await Started(enabled: true);

        appLock.OnBackground();
        appLock.State.ShouldBe(AppLockState.Background);
        _time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        (await appLock.OnForegroundAsync(Ct)).ShouldBe(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));

        appLock.State.ShouldBe(AppLockState.Unlocked);
        _auth.Prompts.ShouldBeEmpty();
        _changes.ShouldBe([AppLockState.Background, AppLockState.Unlocked]);
    }

    [Fact]
    public async Task Five_minutes_or_more_in_the_background_locks_with_the_setting()
    {
        var appLock = await Started(enabled: true);

        appLock.OnBackground();
        _time.Advance(AppLock.LockAfter);
        (await appLock.OnForegroundAsync(Ct)).ShouldBe(AppLock.LockAfter);

        appLock.State.ShouldBe(AppLockState.Locked);
    }

    [Fact]
    public async Task Without_the_setting_the_app_never_locks()
    {
        var appLock = await Started();

        appLock.OnBackground();
        _time.Advance(TimeSpan.FromHours(3));
        await appLock.OnForegroundAsync(Ct);

        appLock.State.ShouldBe(AppLockState.Unlocked);
    }

    [Fact]
    public async Task A_device_that_slept_locks_by_the_wall_clock_although_the_monotonic_clock_stood_still()
    {
        var appLock = await Started(enabled: true);

        appLock.OnBackground();
        _time.Wall += TimeSpan.FromMinutes(10);
        _time.Ticks += TimeSpan.FromSeconds(2).Ticks;
        (await appLock.OnForegroundAsync(Ct)).ShouldBe(TimeSpan.FromMinutes(10));

        appLock.State.ShouldBe(AppLockState.Locked);
    }

    [Fact]
    public async Task A_wall_clock_set_back_locks_and_the_monotonic_clock_still_counts()
    {
        var appLock = await Started(enabled: true);

        appLock.OnBackground();
        _time.Wall -= TimeSpan.FromHours(1);
        _time.Ticks += TimeSpan.FromSeconds(30).Ticks;
        (await appLock.OnForegroundAsync(Ct)).ShouldBe(TimeSpan.FromSeconds(30));

        appLock.State.ShouldBe(AppLockState.Locked);
    }

    [Fact]
    public async Task A_second_foreground_event_changes_nothing()
    {
        var appLock = await Started(enabled: true);
        appLock.OnBackground();
        _time.Advance(TimeSpan.FromMinutes(6));
        await appLock.OnForegroundAsync(Ct);

        (await appLock.OnForegroundAsync(Ct)).ShouldBeNull();

        appLock.State.ShouldBe(AppLockState.Locked);
    }

    [Fact]
    public async Task A_locked_app_stays_locked_through_background_and_foreground()
    {
        var appLock = await Started(enabled: true);
        appLock.OnBackground();
        _time.Advance(TimeSpan.FromMinutes(6));
        await appLock.OnForegroundAsync(Ct);

        appLock.OnBackground();
        appLock.State.ShouldBe(AppLockState.Locked);
        _time.Advance(TimeSpan.FromSeconds(1));
        (await appLock.OnForegroundAsync(Ct)).ShouldBe(TimeSpan.FromSeconds(1));

        appLock.State.ShouldBe(AppLockState.Locked);
    }

    [Fact]
    public async Task Going_back_to_the_background_during_the_decision_leaves_the_app_waiting()
    {
        var appLock = await Started(enabled: true);
        appLock.OnBackground();
        _time.Advance(TimeSpan.FromMinutes(6));
        _auth.AvailabilityGate = new TaskCompletionSource();

        var foreground = appLock.OnForegroundAsync(Ct);
        appLock.OnBackground();
        _auth.AvailabilityGate.SetResult();
        await foreground;

        appLock.State.ShouldBe(AppLockState.Background);
    }

    [Fact]
    public async Task After_a_dismissed_prompt_only_the_button_asks_again_until_the_next_background()
    {
        var appLock = Lock(enabled: true);
        await appLock.InitializeAsync(Ct);
        _auth.Answers.Enqueue(DeviceAuthenticationResult.Cancelled);

        (await appLock.UnlockAsync(automatic: true, Ct)).ShouldBeFalse();
        (await appLock.UnlockAsync(automatic: true, Ct)).ShouldBeFalse();
        _auth.Prompts.Count.ShouldBe(1);

        appLock.OnBackground();
        _time.Advance(TimeSpan.FromSeconds(5));
        await appLock.OnForegroundAsync(Ct);
        _auth.Answers.Enqueue(DeviceAuthenticationResult.Cancelled);
        (await appLock.UnlockAsync(automatic: true, Ct)).ShouldBeFalse();
        _auth.Prompts.Count.ShouldBe(2);

        (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();
        _auth.Prompts.Count.ShouldBe(3);
        appLock.State.ShouldBe(AppLockState.Unlocked);
    }

    [Fact]
    public async Task A_credential_removed_while_locked_opens_the_app_and_turns_the_setting_off()
    {
        var appLock = Lock(enabled: true);
        await appLock.InitializeAsync(Ct);
        _auth.Available = false;

        (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();

        appLock.State.ShouldBe(AppLockState.Unlocked);
        appLock.IsEnabled.ShouldBeFalse();
        _prefs.Values.ShouldNotContainKey(AppLock.EnabledKey);
    }

    [Fact]
    public async Task Unlocking_an_open_app_asks_nothing()
    {
        var appLock = await Started();

        (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();

        _auth.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Turning_the_setting_on_and_off_needs_the_credential()
    {
        var appLock = await Started();

        (await appLock.SetEnabledAsync(true, Ct)).ShouldBe(AppLockChange.Changed);
        _prefs.Values[AppLock.EnabledKey].ShouldBe("true");
        appLock.IsEnabled.ShouldBeTrue();
        (await appLock.GetSettingAsync(Ct)).ShouldBe(new AppLockSetting(true, true));

        _auth.Answers.Enqueue(DeviceAuthenticationResult.Cancelled);
        (await appLock.SetEnabledAsync(false, Ct)).ShouldBe(AppLockChange.Cancelled);
        _prefs.Values[AppLock.EnabledKey].ShouldBe("true");

        (await appLock.SetEnabledAsync(false, Ct)).ShouldBe(AppLockChange.Changed);
        _prefs.Values.ShouldNotContainKey(AppLock.EnabledKey);
        appLock.IsEnabled.ShouldBeFalse();
        _auth.Prompts.ShouldBe(["Turn on the app lock", "Turn off the app lock", "Turn off the app lock"]);
    }

    [Fact]
    public async Task Setting_what_is_already_set_asks_nothing()
    {
        var appLock = await Started();

        (await appLock.SetEnabledAsync(false, Ct)).ShouldBe(AppLockChange.Unchanged);

        _auth.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_a_credential_the_lock_cannot_be_turned_on_and_is_turned_off_without_a_prompt()
    {
        var appLock = await Started();
        _auth.Available = false;

        (await appLock.GetSettingAsync(Ct)).ShouldBe(new AppLockSetting(false, false));
        (await appLock.SetEnabledAsync(true, Ct)).ShouldBe(AppLockChange.Unavailable);
        _prefs.Values[AppLock.EnabledKey] = "true";
        (await appLock.SetEnabledAsync(false, Ct)).ShouldBe(AppLockChange.Changed);

        _prefs.Values.ShouldNotContainKey(AppLock.EnabledKey);
        _auth.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_platform_default_offers_no_lock()
    {
        var none = new NoDeviceAuthenticator();
        var appLock = new AppLock(none, _prefs, _time, NullLogger<AppLock>.Instance);

        (await appLock.GetSettingAsync(Ct)).ShouldBe(new AppLockSetting(false, false));
        (await appLock.SetEnabledAsync(true, Ct)).ShouldBe(AppLockChange.Unavailable);
        (await none.AuthenticateAsync("x", Ct)).ShouldBe(DeviceAuthenticationResult.Unavailable);
    }
}
