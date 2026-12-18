using Otomo.App.Shared.Updates;

namespace Otomo.App.Linux;

/// <summary>
/// Quits the GTK application on its main loop (spec 24 §6.3), as a quit signal does: <c>Program.Main</c> goes on after
/// the loop and quits the embedded server.
/// </summary>
public sealed class GtkAppQuitter : IAppQuitter
{
    // GLib's default priority (G_PRIORITY_DEFAULT).
    private const int DefaultPriority = 0;

    public void Quit() =>
        GLib.Functions.IdleAdd(DefaultPriority, () =>
        {
            Gio.Application.GetDefault()?.Quit();
            return false;
        });
}
