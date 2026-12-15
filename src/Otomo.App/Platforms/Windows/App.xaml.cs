namespace Otomo.App.WinUI;

/// <summary>The WinUI application object; MAUI needs it on Windows. No UI is defined in XAML (spec 21 §1).</summary>
public partial class App : MauiWinUIApplication
{
    public App() => InitializeComponent();

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
