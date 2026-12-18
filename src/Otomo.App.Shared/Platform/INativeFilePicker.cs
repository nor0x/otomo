namespace Otomo.App.Shared.Platform;

/// <summary>What the user may pick (<c>NativeBridge.pickAndUploadFiles</c>), checked by the bridge.</summary>
/// <param name="Multiple">More than one file may be picked.</param>
/// <param name="Accept">Extensions (<c>.pdf</c>) and MIME types (<c>image/*</c>) to offer, as HTML's <c>accept</c>; empty for any file. A hint for the dialog's filter, as in a browser.</param>
public sealed record FilePickRequest(bool Multiple, IReadOnlyList<string> Accept);

/// <summary>A file the user picked. The bridge streams it to the server; it never passes through the web view.</summary>
/// <param name="FileName">The file's name without folders.</param>
/// <param name="ContentType">Its MIME type if the platform knows it, otherwise null (the bridge guesses from the name).</param>
/// <param name="OpenReadAsync">Opens the file for reading.</param>
public sealed record PickedFile(string FileName, string? ContentType, Func<CancellationToken, Task<Stream>> OpenReadAsync);

/// <summary>The platform's file dialog (spec 21 §5.3): Essentials' <c>FilePicker</c> by default, <c>Gtk.FileDialog</c> on Linux.</summary>
public interface INativeFilePicker
{
    /// <summary>Asks the user for files; empty when the user dismisses the dialog.</summary>
    Task<IReadOnlyList<PickedFile>> PickAsync(FilePickRequest request, CancellationToken ct);
}
