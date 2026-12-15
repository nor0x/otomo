namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// The native screens of the embedded server (spec 21 §7): plain MAUI controls, no XAML and no images, English only
/// (native code has no translations; spec 21 §9.1).
/// </summary>
internal static class EmbeddedServerScreens
{
    public const int SplashLines = 8;

    public static string MonospaceFont =>
        OperatingSystem.IsWindows() ? "Consolas" : OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "Menlo" : "monospace";

    /// <summary>The reason line of the error screen.</summary>
    public static string Reason(EmbeddedServerFailure failure) => failure switch
    {
        EmbeddedServerFailure.NotFound => "The server program is missing from this installation.",
        EmbeddedServerFailure.NotReady => $"The server was not ready within {(int)EmbeddedServerManager.ReadyTimeout.TotalSeconds} seconds.",
        EmbeddedServerFailure.CrashedTooOften =>
            $"The server stopped {EmbeddedServerManager.MaxRestarts + 1} times within {(int)EmbeddedServerManager.RestartWindow.TotalMinutes} minutes, so otomo stopped restarting it.",
        _ => "The server could not be started.",
    };

    /// <summary>The last <paramref name="count"/> lines, one per line.</summary>
    public static string Tail(IReadOnlyList<string> lines, int count) =>
        string.Join('\n', lines.Skip(Math.Max(0, lines.Count - count)));
}

/// <summary>The splash (spec 21 §6.2): "otomo", the status, a spinner and the last server output lines.</summary>
internal sealed class EmbeddedServerSplashView : ContentView
{
    private readonly Label _status = new() { Text = "Starting the server…", FontSize = 16, AutomationId = "splash-status" };
    private readonly Label _output = new()
    {
        FontFamily = EmbeddedServerScreens.MonospaceFont,
        FontSize = 11,
        LineBreakMode = LineBreakMode.CharacterWrap,
        AutomationId = "splash-output",
    };

    public EmbeddedServerSplashView()
    {
        Content = new VerticalStackLayout
        {
            Spacing = 12,
            Padding = new Thickness(32),
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = "otomo", FontSize = 32 },
                new HorizontalStackLayout
                {
                    Spacing = 8,
                    Children = { new ActivityIndicator { IsRunning = true, WidthRequest = 20, HeightRequest = 20 }, _status },
                },
                _output,
            },
        };
    }

    public void ShowOutput(IReadOnlyList<string> lines) =>
        _output.Text = EmbeddedServerScreens.Tail(lines, EmbeddedServerScreens.SplashLines);
}

/// <summary>The error screen (spec 21 §5.4, §7): the reason, the server's last lines, "Restart" and "Open data folder".</summary>
internal sealed class EmbeddedServerErrorView : ContentView
{
    private readonly Label _reason = new() { FontSize = 14, AutomationId = "error-reason" };
    private readonly Editor _output = new()
    {
        IsReadOnly = true,
        FontFamily = EmbeddedServerScreens.MonospaceFont,
        FontSize = 11,
        AutoSize = EditorAutoSizeOption.Disabled,
        HeightRequest = 320,
        AutomationId = "error-output",
    };

    public EmbeddedServerErrorView()
    {
        var restart = new Button { Text = "Restart", AutomationId = "error-restart" };
        restart.Clicked += (_, _) => RestartRequested?.Invoke(this, EventArgs.Empty);
        var openFolder = new Button { Text = "Open data folder", AutomationId = "error-open-data-folder" };
        openFolder.Clicked += (_, _) => OpenDataFolderRequested?.Invoke(this, EventArgs.Empty);
        Content = new VerticalStackLayout
        {
            Spacing = 12,
            Padding = new Thickness(32),
            Children =
            {
                new Label { Text = "The server stopped", FontSize = 24 },
                _reason,
                _output,
                new HorizontalStackLayout { Spacing = 8, Children = { restart, openFolder } },
            },
        };
    }

    public event EventHandler? RestartRequested;

    public event EventHandler? OpenDataFolderRequested;

    public void Show(EmbeddedServerFailure failure, IReadOnlyList<string> lines)
    {
        _reason.Text = EmbeddedServerScreens.Reason(failure);
        _output.Text = string.Join('\n', lines);
    }
}
