using AndroidX.Core.View;
using Otomo.App.Shared.Platform;
using AColor = Android.Graphics.Color;

namespace Otomo.App;

/// <summary>
/// The system bars take the page's background (spec 26 §6.7, <c>NativeBridge.setThemeColor</c>): the window's
/// background behind them when the app draws edge to edge (Android 15 and later), their own colors before that, and
/// dark or light bar icons to match.
/// </summary>
public sealed class AndroidThemeColor : IThemeColor
{
    public Task SetAsync(ThemeColor color, CancellationToken ct) =>
        MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window is not { } window)
            {
                return;
            }
            var paint = AColor.Argb(255, color.R, color.G, color.B);
            window.DecorView.SetBackgroundColor(paint);
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                // Deprecated in API 35, where the window draws edge to edge and the background above shows instead.
#pragma warning disable CS0618, CA1422
                window.SetStatusBarColor(paint);
                window.SetNavigationBarColor(paint);
#pragma warning restore CS0618, CA1422
            }
            if (WindowCompat.GetInsetsController(window, window.DecorView) is { } insets)
            {
                insets.AppearanceLightStatusBars = !color.Dark;
                insets.AppearanceLightNavigationBars = !color.Dark;
            }
        });
}
