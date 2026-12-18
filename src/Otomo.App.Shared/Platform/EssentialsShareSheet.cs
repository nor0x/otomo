namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="IShareSheet"/> over MAUI Essentials' <c>Share</c>: a file as a file (D42), otherwise the text and URL (a
/// title alone is shared as the text). The default for every head that does not register its own (spec 21 §9.1, NA-08);
/// Linux has no share sheet and registers its own.
/// </summary>
public sealed class EssentialsShareSheet(IShare share) : IShareSheet
{
    public Task ShareAsync(ShareContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();
        if (content.File is { } file)
        {
            return share.RequestAsync(new ShareFileRequest
            {
                Title = content.Title ?? file.FileName,
                File = new ShareFile(file.Path, file.ContentType),
            });
        }
        return share.RequestAsync(new ShareTextRequest
        {
            Title = content.Title,
            Text = content.Text ?? (content.Url is null ? content.Title : null),
            Uri = content.Url?.AbsoluteUri,
        });
    }
}
