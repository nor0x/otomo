using Otomo.App.Shared.Updates;

namespace Otomo.App.WinUI;

/// <summary>
/// Ends the XAML application on its dispatcher (spec 24 §6.3), as closing the last window does: <c>Program.Main</c> goes
/// on after <c>Application.Start</c> and quits the embedded server.
/// </summary>
public sealed class WindowsAppQuitter : IAppQuitter
{
    public void Quit()
    {
        if (WindowsActivation.Dispatcher is { } dispatcher)
        {
            dispatcher.TryEnqueue(() => Microsoft.UI.Xaml.Application.Current.Exit());
        }
        else
        {
            Microsoft.UI.Xaml.Application.Current.Exit();
        }
    }
}
