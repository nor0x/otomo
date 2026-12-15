namespace Otomo.App.Shared;

/// <summary>The MAUI application every head starts (spec 21 §5.1). Its only window hosts <see cref="MainPage"/>.</summary>
public sealed class App(MainPage mainPage) : Application
{
    protected override Window CreateWindow(IActivationState? activationState) => new(mainPage) { Title = "otomo" };
}
