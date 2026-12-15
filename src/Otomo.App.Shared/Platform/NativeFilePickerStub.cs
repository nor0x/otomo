using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>Stands in for a head's <see cref="INativeFilePicker"/> until NA-08: it opens no dialog and answers like a dismissed one.</summary>
public sealed partial class NativeFilePickerStub(ILogger<NativeFilePickerStub> logger) : INativeFilePicker
{
    public Task<IReadOnlyList<PickedFile>> PickAsync(FilePickRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        LogNotPicked(logger);
        return Task.FromResult<IReadOnlyList<PickedFile>>([]);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The file picker is not implemented yet (NA-08); no file picked")]
    private static partial void LogNotPicked(ILogger logger);
}
