namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="INativeFilePicker"/> over MAUI Essentials' <c>FilePicker</c>. The default for every head that does not
/// register its own (spec 21 §9.1, NA-08); the GTK4 head uses <c>Gtk.FileDialog</c>.
/// </summary>
/// <remarks>
/// The accept list is a hint for the dialog, as in a browser: it becomes a filter only where the platform can express
/// every entry (Android: MIME types, an extension through its known type; Windows: extensions). Elsewhere, or when an
/// entry has no equivalent, the dialog offers every file.
/// </remarks>
public sealed class EssentialsFilePicker(IFilePicker picker, DevicePlatform platform) : INativeFilePicker
{
    public async Task<IReadOnlyList<PickedFile>> PickAsync(FilePickRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        PickOptions? options = FileTypes(request.Accept, platform) is { } types ? new PickOptions { FileTypes = types } : null;
        List<FileResult?> results = [];
        if (request.Multiple)
        {
            results.AddRange(await picker.PickMultipleAsync(options).ConfigureAwait(false) ?? []);
        }
        else
        {
            results.Add(await picker.PickAsync(options).ConfigureAwait(false));
        }
        return [.. results.OfType<FileResult>().Select(r => new PickedFile(r.FileName, r.ContentType, _ => r.OpenReadAsync()))];
    }

    /// <summary>The filter for <paramref name="accept"/> on <paramref name="platform"/>, or null for every file.</summary>
    public static FilePickerFileType? FileTypes(IReadOnlyList<string> accept, DevicePlatform platform) =>
        FilterFor(accept, platform) is { } types
            ? new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>> { [platform] = types })
            : null;

    /// <summary>The entries of the filter for <paramref name="accept"/> on <paramref name="platform"/>, or null for every file.</summary>
    public static IReadOnlyList<string>? FilterFor(IReadOnlyList<string> accept, DevicePlatform platform)
    {
        ArgumentNullException.ThrowIfNull(accept);
        if (accept.Count == 0)
        {
            return null;
        }
        List<string> types = [];
        foreach (var entry in accept)
        {
            var isExtension = entry.StartsWith('.');
            if (platform == DevicePlatform.Android)
            {
                var type = isExtension ? Files.FileContentTypes.FromFileName("f" + entry) : entry;
                if (type == Files.FileContentTypes.Default)
                {
                    return null;
                }
                types.Add(type);
            }
            else if (platform == DevicePlatform.WinUI && isExtension)
            {
                types.Add(entry);
            }
            else
            {
                return null;
            }
        }
        return [.. types.Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
