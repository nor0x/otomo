using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

/// <summary>
/// The file dialog on Linux (spec 21 §5.3, D37, D42): <c>Gtk.FileDialog</c>, modal to the app's window. GTK uses the
/// portal's chooser where xdg-desktop-portal offers one and its own otherwise.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The accept list becomes one filter of suffixes and MIME types, offered first, plus "All files": it is a hint, as
/// in a browser.</item>
/// <item>The dialog starts in the folder of the last picked file of this run, otherwise the home folder (without one,
/// GTK opens "Recent").</item>
/// <item>A dismissed dialog (GTK reports it as a <c>GLib.GException</c>) gives no files. One dialog at a time: a second
/// call while one is open answers <c>cancelled</c>.</item>
/// <item>Only regular files with a local path can be uploaded (a portal's files have one); anything else answers
/// <c>upload_failed</c> before any upload starts.</item>
/// </list>
/// </remarks>
internal sealed partial class GtkFilePicker(ILogger<GtkFilePicker> logger) : INativeFilePicker
{
    private int _open;
    private string? _lastFolder;

    public async Task<IReadOnlyList<PickedFile>> PickAsync(FilePickRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _open, 1) == 1)
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.Cancelled, "A file dialog is already open.");
        }
        try
        {
            var picked = await GtkThread.RunAsync(() => AskAsync(request));
            if (picked is null)
            {
                LogDismissed(logger);
                return [];
            }
            if (picked.Any(p => p.Path is null || !p.Regular))
            {
                throw new NativeBridgeException(NativeBridgeErrorCodes.UploadFailed, "Only files on this computer can be attached.");
            }
            _lastFolder = Path.GetDirectoryName(picked[0].Path);
            LogPicked(logger, picked.Count);
            return [.. picked.Select(p => new PickedFile(Path.GetFileName(p.Path!), null, _ => Task.FromResult<Stream>(
                new FileStream(p.Path!, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))))];
        }
        finally
        {
            Volatile.Write(ref _open, 0);
        }
    }

    /// <summary>Where file dialogs start without an earlier pick: the home folder.</summary>
    internal static string StartFolder() =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home && Directory.Exists(home) ? home : "/";

    private async Task<List<(string? Path, bool Regular)>?> AskAsync(FilePickRequest request)
    {
        var dialog = Gtk.FileDialog.New();
        dialog.SetTitle(request.Multiple ? "Attach files" : "Attach a file");
        dialog.SetModal(true);
        dialog.SetInitialFolder(Gio.FileHelper.NewForPath(_lastFolder is { } last && Directory.Exists(last) ? last : StartFolder()));
        if (Filter(request.Accept) is { } accepted)
        {
            var all = Gtk.FileFilter.New();
            all.SetName("All files");
            all.AddPattern("*");
            var filters = Gio.ListStore.New<Gtk.FileFilter>();
            filters.Append(accepted);
            filters.Append(all);
            dialog.SetFilters(filters);
            dialog.SetDefaultFilter(accepted);
        }
        List<Gio.File> files = [];
        try
        {
            if (request.Multiple)
            {
                var list = await dialog.OpenMultipleAsync(GtkThread.Window!);
                for (uint i = 0; i < (list?.GetNItems() ?? 0); i++)
                {
                    if (list!.GetObject(i) is Gio.File file)
                    {
                        files.Add(file);
                    }
                }
            }
            else if (await dialog.OpenAsync(GtkThread.Window!) is { } file)
            {
                files.Add(file);
            }
        }
        catch (GLib.GException)
        {
            return null;
        }
        if (files.Count == 0)
        {
            return null;
        }
        return [.. files.Select(f => (f.GetPath(), f.QueryFileType(Gio.FileQueryInfoFlags.None, null) == Gio.FileType.Regular))];
    }

    /// <summary>The filter for the accept list (checked by the bridge: <c>.ext</c> or a MIME type), or null for none.</summary>
    internal static Gtk.FileFilter? Filter(IReadOnlyList<string> accept)
    {
        if (accept.Count == 0)
        {
            return null;
        }
        var filter = Gtk.FileFilter.New();
        filter.SetName("Accepted files");
        foreach (var entry in accept)
        {
            if (entry.StartsWith('.'))
            {
                filter.AddSuffix(entry[1..]);
            }
            else
            {
                filter.AddMimeType(entry);
            }
        }
        return filter;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "File dialog: {Count} file(s) picked")]
    private static partial void LogPicked(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "File dialog: dismissed, no file picked")]
    private static partial void LogDismissed(ILogger logger);
}
