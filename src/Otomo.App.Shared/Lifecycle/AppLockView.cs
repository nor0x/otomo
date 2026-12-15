namespace Otomo.App.Shared.Lifecycle;

/// <summary>
/// The lock screen (spec 21 §6.6, D43): plain MAUI controls, English only, like the server's screens (§7). It covers
/// the app while it is in the background with the lock on (so the app switcher shows no content), and while
/// <see cref="AppLockState.Locked"/> it offers "Unlock". It offers nothing else: no profile, no link, no setting.
/// </summary>
internal sealed class AppLockView : ContentView
{
    private readonly Label _text = new()
    {
        Text = "Unlock with your device's biometrics, PIN or passcode to continue.",
        FontSize = 14,
        HorizontalTextAlignment = TextAlignment.Center,
        AutomationId = "lock-text",
    };

    private readonly Button _unlock = new() { Text = "Unlock", AutomationId = "lock-unlock" };

    public AppLockView()
    {
        _unlock.Clicked += (_, _) => UnlockRequested?.Invoke(this, EventArgs.Empty);
        Content = new VerticalStackLayout
        {
            Spacing = 16,
            Padding = new Thickness(32),
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = "otomo", FontSize = 32, HorizontalTextAlignment = TextAlignment.Center },
                _text,
                _unlock,
            },
        };
    }

    /// <summary>The user asked to unlock.</summary>
    public event EventHandler? UnlockRequested;

    /// <summary>Locked: the text and "Unlock"; otherwise (a cover in the background) only the name.</summary>
    public void Show(bool locked)
    {
        _text.IsVisible = locked;
        _unlock.IsVisible = locked;
    }
}
