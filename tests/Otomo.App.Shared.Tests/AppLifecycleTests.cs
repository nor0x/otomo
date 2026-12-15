using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// <see cref="AppLifecycle"/> with <see cref="AppLock"/> and <see cref="DeepLinkRouter"/>: the resumed message, the
/// automatic prompt, and links that wait for the page and the unlock (spec 21 §6.4–§6.6, NA-09).
/// </summary>
public sealed class AppLifecycleTests
{
    private readonly FakeAuthenticator _auth = new();
    private readonly FakePreferences _prefs = new();
    private readonly SplitTime _time = new();
    private readonly FakeWebHost _host = new();
    private readonly AppLock _lock;
    private readonly AppLifecycle _lifecycle;
    private readonly DeepLinkRouter _router;

    public AppLifecycleTests()
    {
        _lock = new AppLock(_auth, _prefs, _time, NullLogger<AppLock>.Instance);
        _lifecycle = new AppLifecycle(_lock, NullLogger<AppLifecycle>.Instance, _host);
        _router = new DeepLinkRouter(NullLogger<DeepLinkRouter>.Instance, _host, _lock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void TurnOn() => _prefs.Values[AppLock.EnabledKey] = "true";

    [Fact]
    public async Task The_page_hears_how_long_the_app_was_in_the_background()
    {
        await _lock.InitializeAsync(Ct);
        _host.SetState(WebPageState.Loaded);

        _lifecycle.OnStopped();
        _time.Advance(TimeSpan.FromMinutes(10));
        await _lifecycle.OnResumedAsync();
        await _lifecycle.OnActivatedAsync();

        _host.Sent.ShouldBe([NativeHostScript.ResumedMessage(TimeSpan.FromMinutes(10))]);
        _host.Sent[0].ShouldBe("""{"type":"resumed","backgroundMs":600000}""");
    }

    [Fact]
    public async Task Activation_without_a_background_sends_nothing()
    {
        await _lock.InitializeAsync(Ct);
        _host.SetState(WebPageState.Loaded);

        await _lifecycle.OnActivatedAsync();

        _host.Sent.ShouldBeEmpty();
        _lock.State.ShouldBe(AppLockState.Unlocked);
    }

    [Fact]
    public async Task No_message_reaches_a_page_that_is_not_loaded()
    {
        await _lock.InitializeAsync(Ct);
        _host.SetState(WebPageState.Loading);

        _lifecycle.OnStopped();
        _time.Advance(TimeSpan.FromMinutes(1));
        await _lifecycle.OnResumedAsync();

        _host.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task After_five_minutes_the_lock_prompts_on_activation_not_on_resume()
    {
        TurnOn();
        await _lock.InitializeAsync(Ct);
        await _lock.UnlockAsync(automatic: false, Ct);
        _auth.Prompts.Clear();
        _host.SetState(WebPageState.Loaded);

        _lifecycle.OnStopped();
        _time.Advance(TimeSpan.FromMinutes(6));
        await _lifecycle.OnResumedAsync();
        _lock.State.ShouldBe(AppLockState.Locked);
        _auth.Prompts.ShouldBeEmpty();
        // The SPA resyncs behind the lock screen.
        _host.Sent.ShouldBe([NativeHostScript.ResumedMessage(TimeSpan.FromMinutes(6))]);

        await _lifecycle.OnActivatedAsync();

        _auth.Prompts.ShouldBe(["Unlock otomo"]);
        _lock.State.ShouldBe(AppLockState.Unlocked);
    }

    [Fact]
    public async Task A_link_that_resumes_the_app_waits_for_the_lock_and_arrives_after_unlocking()
    {
        TurnOn();
        await _lock.InitializeAsync(Ct);
        await _lock.UnlockAsync(automatic: false, Ct);
        _host.SetState(WebPageState.Loaded);

        _lifecycle.OnStopped();
        _time.Advance(TimeSpan.FromMinutes(6));
        // Android delivers the tap (OnNewIntent) before the activity restarts.
        _router.Open("otomo://open?route=/inbox").ShouldBeTrue();
        _auth.Answers.Enqueue(DeviceAuthenticationResult.Cancelled);
        await _lifecycle.OnResumedAsync();
        await _lifecycle.OnActivatedAsync();

        _lock.State.ShouldBe(AppLockState.Locked);
        _router.Pending.ShouldBe("/inbox");
        _host.Sent.ShouldNotContain(NativeHostScript.DeepLinkMessage("/inbox"));

        (await _lock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();

        (await NextDeepLink()).ShouldBe(NativeHostScript.DeepLinkMessage("/inbox"));
        _router.Pending.ShouldBeNull();
    }

    [Fact]
    public async Task A_link_while_in_the_background_arrives_on_return_under_five_minutes()
    {
        await _lock.InitializeAsync(Ct);
        _host.SetState(WebPageState.Loaded);

        _lifecycle.OnStopped();
        _router.Open("otomo://open?route=/agents").ShouldBeTrue();
        _router.Pending.ShouldBe("/agents");
        _time.Advance(TimeSpan.FromSeconds(3));
        await _lifecycle.OnResumedAsync();

        (await NextDeepLink()).ShouldBe(NativeHostScript.DeepLinkMessage("/agents"));
    }

    [Fact]
    public async Task A_link_that_starts_the_app_waits_for_the_page_and_the_fresh_start_decision()
    {
        TurnOn();
        _router.Open("otomo://open?route=/inbox").ShouldBeTrue();
        _host.SetState(WebPageState.Loaded);
        _router.Pending.ShouldBe("/inbox");

        await _lock.InitializeAsync(Ct);
        _router.Pending.ShouldBe("/inbox");
        _host.Sent.ShouldBeEmpty();

        await _lock.UnlockAsync(automatic: true, Ct);

        (await NextDeepLink()).ShouldBe(NativeHostScript.DeepLinkMessage("/inbox"));
    }

    [Fact]
    public void Resumed_messages_carry_whole_milliseconds_within_the_limit()
    {
        NativeHostScript.ResumedMessage(TimeSpan.FromTicks(-5)).ShouldBe("""{"type":"resumed","backgroundMs":0}""");
        NativeHostScript.ResumedMessage(TimeSpan.FromMilliseconds(1234.9)).ShouldBe("""{"type":"resumed","backgroundMs":1234}""");
        NativeHostScript.ResumedMessage(TimeSpan.FromDays(400))
            .ShouldBe($$"""{"type":"resumed","backgroundMs":{{NativeHostScript.MaxBackgroundMs}}}""");
    }

    private async Task<string> NextDeepLink()
    {
        while (true)
        {
            var message = await _host.NextMessage();
            if (message.Contains("\"deepLink\"", StringComparison.Ordinal))
            {
                return message;
            }
        }
    }
}
