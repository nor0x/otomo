using Otomo.App.Shared.Lifecycle;

namespace Otomo.App.Shared;

/// <summary>
/// The MAUI application every head starts (spec 21 §5.1). Its only window hosts <see cref="MainPage"/>;
/// <see cref="AppLifecycle"/> follows the window's background and foreground (NA-09).
/// </summary>
public sealed class App(MainPage mainPage, AppLifecycle lifecycle) : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(mainPage) { Title = "otomo" };
        lifecycle.Attach(window);
        return window;
    }
}
