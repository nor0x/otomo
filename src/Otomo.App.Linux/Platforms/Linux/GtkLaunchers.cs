using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Linux;

/// <summary>
/// Opens <c>http</c>, <c>https</c> and <c>mailto</c> URLs outside the app on Linux (spec 21 §8, D42): <c>Gtk.UriLauncher</c>
/// with the app's window as parent, which uses the OpenURI portal in a sandbox and GIO's default handler otherwise (with
/// the activation token that lets the browser come to the front).
/// </summary>
internal sealed partial class GtkExternalLauncher(ILogger<GtkExternalLauncher> logger) : IExternalLauncher
{
    public async Task OpenAsync(Uri url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ct.ThrowIfCancellationRequested();
        // The bridge and the navigation rule checked it already; a launcher never opens another scheme (D16).
        if (!WebNavigationPolicy.CanOpenExternally(url))
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument, "Only http, https and mailto URLs open outside the app.");
        }
        bool opened;
        try
        {
            opened = await GtkThread.RunAsync(() => Gtk.UriLauncher.New(url.AbsoluteUri).LaunchAsync(GtkThread.Window!));
        }
        catch (GLib.GException)
        {
            opened = false;
        }
        if (!opened)
        {
            LogNotOpened(logger, url.Scheme, LoggedHost(url));
            throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "No program on this computer opens this kind of link.");
        }
        LogOpened(logger, url.Scheme, LoggedHost(url));
    }

    // The host of a web URL; nothing of a mail address.
    private static string LoggedHost(Uri url) => url.Scheme == Uri.UriSchemeMailto ? "-" : url.Host;

    [LoggerMessage(Level = LogLevel.Information, Message = "Opened a {Scheme} URL outside the app (host {Host})")]
    private static partial void LogOpened(ILogger logger, string scheme, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nothing on this computer opened a {Scheme} URL (host {Host})")]
    private static partial void LogNotOpened(ILogger logger, string scheme, string host);
}

/// <summary>
/// "Open data folder" on Linux (spec 21 §5.4, D42): <c>Gtk.FileLauncher</c> on the folder, which opens it in the file
/// manager (the default handler of <c>inode/directory</c>, or the portal in a sandbox).
/// </summary>
internal sealed partial class GtkFolderLauncher(ILogger<GtkFolderLauncher> logger) : IFolderLauncher
{
    public async Task OpenFolderAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            throw new DirectoryNotFoundException("The folder to open does not exist.");
        }
        bool opened;
        try
        {
            opened = await GtkThread.RunAsync(() => Gtk.FileLauncher.New(Gio.FileHelper.NewForPath(path)).LaunchAsync(GtkThread.Window!));
        }
        catch (GLib.GException)
        {
            opened = false;
        }
        if (!opened)
        {
            LogNotOpened(logger);
            throw new IOException("No program on this computer opens folders.");
        }
        LogOpened(logger);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Opened the data folder in the file manager")]
    private static partial void LogOpened(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nothing opened the data folder")]
    private static partial void LogNotOpened(ILogger logger);
}
