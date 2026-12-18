using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// <see cref="NotificationPermissionGate"/>: the permission is asked for on the next return to the foreground after a
/// notification needed it, at most once per install (spec 21 §9.1, NA-08 on Android).
/// </summary>
public sealed class NotificationPermissionGateTests : IDisposable
{
    private readonly FakePermission _permission = new();
    private readonly FakePreferences _prefs = new();
    private readonly AppLock _lock = new(new FakeAuthenticator(), new FakePreferences(), new SplitTime(), NullLogger<AppLock>.Instance);
    private readonly NotificationPermissionGate _gate;

    public NotificationPermissionGateTests() =>
        _gate = new NotificationPermissionGate(_permission, _prefs, _lock, NullLogger<NotificationPermissionGate>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _gate.Dispose();
        _lock.Dispose();
    }

    /// <summary>The app goes to the background and comes back (no lock: it turns Unlocked).</summary>
    private async Task BackgroundAndReturn()
    {
        await _lock.InitializeAsync(Ct);
        _lock.OnBackground();
        await _lock.OnForegroundAsync(Ct);
    }

    [Fact]
    public async Task With_the_permission_notifications_show_and_nothing_is_asked()
    {
        _permission.Granted = true;

        (await _gate.AllowsAsync(Ct)).ShouldBeTrue();

        _gate.IsWanted.ShouldBeFalse();
        await BackgroundAndReturn();
        _permission.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task Without_it_the_notification_is_not_shown_and_the_question_waits_for_the_foreground()
    {
        (await _gate.AllowsAsync(Ct)).ShouldBeFalse();
        (await _gate.AllowsAsync(Ct)).ShouldBeFalse();

        _gate.IsWanted.ShouldBeTrue();
        _permission.Requests.ShouldBe(0);
        await BackgroundAndReturn();
        await _permission.Asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        _permission.Requests.ShouldBe(1);
        _prefs.Values[NotificationPermissionGate.AskedKey].ShouldBe("true");
        _gate.IsWanted.ShouldBeFalse();
    }

    [Fact]
    public async Task A_granted_answer_lets_the_next_notification_show()
    {
        _permission.Answer = true;
        await _gate.AllowsAsync(Ct);

        await _gate.AskIfWantedAsync(Ct);

        (await _gate.AllowsAsync(Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task The_app_asks_at_most_once_per_install()
    {
        await _gate.AllowsAsync(Ct);
        await _gate.AskIfWantedAsync(Ct);

        (await _gate.AllowsAsync(Ct)).ShouldBeFalse();
        _gate.IsWanted.ShouldBeFalse();
        await _gate.AskIfWantedAsync(Ct);
        _permission.Requests.ShouldBe(1);

        using var afterRestart = new NotificationPermissionGate(_permission, _prefs, _lock, NullLogger<NotificationPermissionGate>.Instance);
        (await afterRestart.AllowsAsync(Ct)).ShouldBeFalse();
        afterRestart.IsWanted.ShouldBeFalse();
    }

    [Fact]
    public async Task The_question_is_recorded_before_it_shows()
    {
        _permission.OnRequest = () => _prefs.Values.ContainsKey(NotificationPermissionGate.AskedKey).ShouldBeTrue();
        await _gate.AllowsAsync(Ct);

        await _gate.AskIfWantedAsync(Ct);

        _permission.Requests.ShouldBe(1);
    }

    [Fact]
    public async Task Nothing_is_asked_without_a_notification_that_needed_it()
    {
        await BackgroundAndReturn();
        await _gate.AskIfWantedAsync(Ct);

        _permission.Requests.ShouldBe(0);
        _prefs.Values.ShouldNotContainKey(NotificationPermissionGate.AskedKey);
    }

    [Fact]
    public async Task A_permission_given_in_the_settings_meanwhile_is_not_asked_for()
    {
        await _gate.AllowsAsync(Ct);
        _permission.Granted = true;

        await _gate.AskIfWantedAsync(Ct);

        _permission.Requests.ShouldBe(0);
        _prefs.Values.ShouldNotContainKey(NotificationPermissionGate.AskedKey);
    }

    [Fact]
    public async Task The_lock_screen_holds_the_question_until_the_app_is_unlocked()
    {
        var auth = new FakeAuthenticator();
        var prefs = new FakePreferences();
        prefs.Values[AppLock.EnabledKey] = "true";
        using var appLock = new AppLock(auth, prefs, new SplitTime(), NullLogger<AppLock>.Instance);
        using var gate = new NotificationPermissionGate(_permission, _prefs, appLock, NullLogger<NotificationPermissionGate>.Instance);
        await gate.AllowsAsync(Ct);

        (await appLock.InitializeAsync(Ct)).ShouldBe(AppLockState.Locked);
        _permission.Requests.ShouldBe(0);
        auth.Answers.Enqueue(DeviceAuthenticationResult.Succeeded);
        (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();

        await _permission.Asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        _permission.Requests.ShouldBe(1);
    }

    private sealed class FakePermission : INotificationPermission
    {
        private int _requests;

        public bool Granted { get; set; }
        public bool Answer { get; set; }
        public Action? OnRequest { get; set; }
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests => Volatile.Read(ref _requests);

        public Task<bool> IsGrantedAsync(CancellationToken ct) => Task.FromResult(Granted);

        public Task<bool> RequestAsync(CancellationToken ct)
        {
            OnRequest?.Invoke();
            Interlocked.Increment(ref _requests);
            Granted = Answer;
            Asked.TrySetResult();
            return Task.FromResult(Answer);
        }
    }
}
