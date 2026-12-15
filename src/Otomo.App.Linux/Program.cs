using Microsoft.Maui.Platforms.Linux.Gtk4.Platform;

namespace Otomo.App.Linux;

/// <summary>The GTK4 entry point. The application ID is the head's <c>ApplicationId</c> (assembly metadata).</summary>
public sealed class Program : GtkMauiApplication
{
    /// <summary>Packaging installs the <c>.desktop</c> file with the <c>otomo://</c> handler (spec 21 §9.1, NA-10).</summary>
    protected override bool CreateDesktopEntry => false;

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public static void Main(string[] args) => new Program().Run(args);
}
