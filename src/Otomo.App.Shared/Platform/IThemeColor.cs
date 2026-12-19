namespace Otomo.App.Shared.Platform;

/// <summary>An opaque sRGB color the app paints behind the system bars, and whether it is dark.</summary>
public readonly record struct ThemeColor(byte R, byte G, byte B, bool Dark);

/// <summary>
/// The app's background behind the system bars (spec 26 §6.7, <c>NativeBridge.setThemeColor</c>): the page sends it
/// whenever its painted background changes (light or dark mode, an app-wide theme).
/// </summary>
public interface IThemeColor
{
    /// <summary>Colors the system bars with <paramref name="color"/> and picks light or dark bar icons for it.</summary>
    Task SetAsync(ThemeColor color, CancellationToken ct);
}

/// <summary>
/// For a platform that does not color its bars from the page: does nothing. iOS, macOS, Windows and Linux keep it
/// until their own code exists; Android has <c>AndroidThemeColor</c>.
/// </summary>
public sealed class NoThemeColor : IThemeColor
{
    public Task SetAsync(ThemeColor color, CancellationToken ct) => Task.CompletedTask;
}
