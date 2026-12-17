using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Otomo.App.Shared.WebHost;

namespace Otomo.App;

/// <remarks>
/// <c>otomo://</c> links (spec 21 §6.5, NA-08): the intent filter takes every <c>otomo:</c> URI that another app or the
/// browser opens, and clicked notifications start the activity the same way (<see cref="AndroidLocalNotifications"/>).
/// <c>singleTask</c> keeps one instance, so a link reaches the running app through <see cref="OnNewIntent"/>; a link
/// that starts the app comes through <see cref="OnCreate"/>. Both hand it to <see cref="DeepLinkRouter"/>, which checks it
/// and holds it until the page has loaded and the app is unlocked (D42, D43).
/// </remarks>
[Activity(
    Theme = "@style/Maui.MainTheme.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = DeepLink.Scheme)]
public sealed class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        OpenLink(Intent, restored: savedInstanceState is not null);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        OpenLink(intent, restored: false);
    }

    private static void OpenLink(Intent? intent, bool restored)
    {
        if (intent is null)
        {
            return;
        }
        var fromHistory = intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory);
        if (DeepLinkIntent.LinkToOpen(intent.Action, intent.DataString, fromHistory, restored) is { } link)
        {
            IPlatformApplication.Current?.Services.GetService<DeepLinkRouter>()?.Open(link);
        }
    }
}
