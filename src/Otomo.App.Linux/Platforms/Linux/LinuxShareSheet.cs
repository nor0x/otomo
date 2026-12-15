using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Files;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

/// <summary>
/// Sharing on Linux, which has no share sheet (D42): a file goes through a Save dialog to where the user chooses; text,
/// a URL or a title goes to the clipboard (<see cref="ShareContent.ClipboardText"/>). Dismissing the dialog shares
/// nothing and is not an error, like dismissing a share sheet.
/// </summary>
internal sealed partial class LinuxShareSheet(ServerFileDownloader downloads, ILogger<LinuxShareSheet> logger) : IShareSheet
{
    public async Task ShareAsync(ShareContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();
        if (content.File is { } file)
        {
            try
            {
                if (await AskWhereAsync(file) is { } target)
                {
                    // A copy, not a move: the new file gets the user's usual mode, not the download's 0600.
                    File.Copy(file.Path, target, overwrite: true);
                    LogSaved(logger);
                }
            }
            finally
            {
                downloads.Delete(file);
            }
            return;
        }
        if (content.ClipboardText is { } text)
        {
            await GtkThread.RunAsync(() => Gdk.Display.GetDefault()?.GetClipboard().SetText(text));
            LogCopied(logger);
        }
    }

    private static Task<string?> AskWhereAsync(DownloadedFile file) => GtkThread.RunAsync(async () =>
    {
        var dialog = Gtk.FileDialog.New();
        dialog.SetTitle("Save a copy");
        dialog.SetModal(true);
        dialog.SetInitialName(file.FileName);
        dialog.SetInitialFolder(Gio.FileHelper.NewForPath(GtkFilePicker.StartFolder()));
        try
        {
            return (await dialog.SaveAsync(GtkThread.Window!))?.GetPath();
        }
        catch (GLib.GException)
        {
            return null; // Dismissed (or the dialog failed): nothing saved.
        }
    });

    [LoggerMessage(Level = LogLevel.Information, Message = "Share: saved a copy of the file")]
    private static partial void LogSaved(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Share: copied to the clipboard")]
    private static partial void LogCopied(ILogger logger);
}
