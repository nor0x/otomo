namespace Otomo.App.WinUI;

/// <summary>
/// The WinUI application object; MAUI needs it on Windows. No UI is defined in XAML (spec 21 §1). <see cref="Program"/>
/// starts it.
/// </summary>
public partial class App : MauiWinUIApplication
{
    public App() => InitializeComponent();

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);
        var services = IPlatformApplication.Current!.Services;
#if !OTOMO_MSIX
        // The unpackaged app (the zip) registers itself for otomo:// links at every start (D62).
        WindowsProtocolRegistrar.Register(services);
#endif
        WindowsActivation.Launched(services);
    }
}
