using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// Stands in for each desktop platform's folder launcher until NA-08: it opens nothing and logs that it did nothing.
/// Heads replace it by registering their own <see cref="IFolderLauncher"/>.
/// </summary>
public sealed partial class FolderLauncherStub(ILogger<FolderLauncherStub> logger) : IFolderLauncher
{
    public Task OpenFolderAsync(string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        LogNotOpened(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Opening a folder is not implemented yet (NA-08); the data folder was not opened")]
    private static partial void LogNotOpened(ILogger logger);
}
