using Otomo.App.Shared.Files;

namespace Otomo.App.Shared.Platform;

/// <summary>What to share (<c>NativeBridge.share</c>), checked by the bridge: at least one of the four is set.</summary>
/// <param name="Title">A title, up to 200 characters.</param>
/// <param name="Text">Text, up to 10,000 characters.</param>
/// <param name="Url">An absolute http or https URL.</param>
/// <param name="File">
/// For a <c>fileId</c> share: the file, already downloaded from the active server (D42). The sheet shares the file
/// itself; its folder is the downloader's (<see cref="ServerFileDownloader"/>).
/// </param>
public sealed record ShareContent(string? Title, string? Text, Uri? Url, DownloadedFile? File)
{
    /// <summary>
    /// What a platform without a share sheet copies to the clipboard (D42): the URL if there is one, else the text, else
    /// the title, as the web bridge's fallback does. Null when only a file is shared.
    /// </summary>
    public string? ClipboardText => Url?.AbsoluteUri ?? Text ?? Title;
}

/// <summary>
/// The platform's share sheet (spec 19 §5.6, D42). Where there is none (Linux), the head copies
/// <see cref="ShareContent.ClipboardText"/> and saves a file through a Save dialog.
/// </summary>
public interface IShareSheet
{
    /// <summary>Shares <paramref name="content"/>; returns when the sheet (or dialog) is done or was dismissed.</summary>
    Task ShareAsync(ShareContent content, CancellationToken ct);
}
