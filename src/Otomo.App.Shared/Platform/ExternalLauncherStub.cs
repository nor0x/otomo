using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// Stands in for each platform's launcher until NA-08: it opens nothing and logs the URL's scheme and host (never its
/// path or query, which can carry tokens). Heads replace it by registering their own <see cref="IExternalLauncher"/>.
/// </summary>
public sealed partial class ExternalLauncherStub(ILogger<ExternalLauncherStub> logger) : IExternalLauncher
{
    public Task OpenAsync(Uri url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        LogNotOpened(logger, url.Scheme, url.IsAbsoluteUri ? url.Host : "");
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OpenExternal is not implemented yet (NA-08); not opened: {Scheme}://{Host}/…")]
    private static partial void LogNotOpened(ILogger logger, string scheme, string host);
}
