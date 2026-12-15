using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>Stands in for a head's <see cref="IShareSheet"/> until NA-08: it shares nothing and logs that (never the content).</summary>
public sealed partial class ShareSheetStub(ILogger<ShareSheetStub> logger) : IShareSheet
{
    public Task ShareAsync(ShareContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        LogNotShared(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Share is not implemented yet (NA-08); nothing shared")]
    private static partial void LogNotShared(ILogger logger);
}
