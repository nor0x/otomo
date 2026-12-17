using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// <see cref="DeepLinkIntent"/> and <see cref="LocalNotificationIds"/>: which Android activity starts carry a link
/// (spec 21 §6.5, NA-08), and that a link from one still waits for the app lock (D43).
/// </summary>
public sealed class DeepLinkIntentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("otomo://open?route=%2Finbox")]
    [InlineData("OTOMO://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD")]
    [InlineData("otomo:whatever")] // The router decides; this only picks otomo: links out of VIEW intents.
    public void A_view_intent_with_an_otomo_uri_is_handed_on(string data) =>
        DeepLinkIntent.LinkToOpen(DeepLinkIntent.ActionView, data, fromHistory: false, restored: false).ShouldBe(data);

    [Theory]
    [InlineData("android.intent.action.MAIN", "otomo://open?route=%2Finbox")]
    [InlineData(DeepLinkIntent.ActionView, "https://otomo.example/inbox")]
    [InlineData(DeepLinkIntent.ActionView, "otomox://open?route=%2Finbox")]
    [InlineData(DeepLinkIntent.ActionView, "")]
    [InlineData(DeepLinkIntent.ActionView, null)]
    [InlineData(null, "otomo://open?route=%2Finbox")]
    public void Other_intents_carry_no_link(string? action, string? data) =>
        DeepLinkIntent.LinkToOpen(action, data, fromHistory: false, restored: false).ShouldBeNull();

    [Fact]
    public void An_intent_from_the_recents_screen_or_a_restored_activity_is_not_opened_again()
    {
        DeepLinkIntent.LinkToOpen(DeepLinkIntent.ActionView, "otomo://open?route=%2Finbox", fromHistory: true, restored: false).ShouldBeNull();
        DeepLinkIntent.LinkToOpen(DeepLinkIntent.ActionView, "otomo://open?route=%2Finbox", fromHistory: false, restored: true).ShouldBeNull();
    }

    [Fact]
    public async Task A_link_that_starts_a_locked_app_waits_until_it_is_unlocked()
    {
        var host = new FakeWebHost();
        var auth = new FakeAuthenticator();
        var prefs = new FakePreferences();
        prefs.Values[AppLock.EnabledKey] = "true";
        using var appLock = new AppLock(auth, prefs, new SplitTime(), NullLogger<AppLock>.Instance);
        var router = new DeepLinkRouter(NullLogger<DeepLinkRouter>.Instance, host, appLock);
        var link = DeepLinkIntent.LinkToOpen(DeepLinkIntent.ActionView, DeepLink.OpenLink("/inbox"), fromHistory: false, restored: false);

        router.Open(link).ShouldBeTrue();
        host.SetState(WebPageState.Loaded);
        (await appLock.InitializeAsync(Ct)).ShouldBe(AppLockState.Locked);

        host.Sent.ShouldBeEmpty();
        router.Pending.ShouldBe("/inbox");
        auth.Answers.Enqueue(DeviceAuthenticationResult.Succeeded);
        (await appLock.UnlockAsync(automatic: false, Ct)).ShouldBeTrue();
        (await host.NextMessage()).ShouldBe(NativeHostScript.DeepLinkMessage("/inbox"));
    }

    [Fact]
    public void Notifications_for_one_route_share_an_id_that_does_not_show_the_route()
    {
        var id = LocalNotificationIds.For("/agents/a/threads/t");

        LocalNotificationIds.For("/agents/a/threads/t").ShouldBe(id);
        LocalNotificationIds.For("/inbox").ShouldNotBe(id);
        id.ShouldStartWith("otomo-route-");
        id.ShouldNotContain("agents");
        LocalNotificationIds.For(null).ShouldNotBe(LocalNotificationIds.For(null));
    }
}
