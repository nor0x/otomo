using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared.Bridge;

/// <summary>
/// The .NET side of the SPA's <c>NativeBridge</c> (spec 21 §5.3). NA-03 has the calls the web host needs:
/// <c>getConnection</c> (the SPA's first call; it proves the round trip) and <c>openExternal</c> (the launcher the
/// navigation rule uses too). NA-04 adds the other methods.
/// </summary>
public sealed class NativeBridgeTarget(ActiveConnection connection, IExternalLauncher launcher)
{
    /// <summary>The active connection, or <see cref="NativeConnection.None"/> until a profile is active (NA-05, NA-07).</summary>
    public Task<NativeConnection> GetConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(connection.Current ?? NativeConnection.None);
    }

    /// <summary>Opens an <c>http</c>, <c>https</c> or <c>mailto</c> URL outside the app; other URLs are refused.</summary>
    public Task OpenExternalAsync(OpenExternalArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!Uri.TryCreate(args.Url, UriKind.Absolute, out var url) || !WebNavigationPolicy.CanOpenExternally(url))
        {
            throw new NativeBridgeException("invalid_argument", "openExternal takes an absolute http, https or mailto URL.");
        }
        return launcher.OpenAsync(url, ct);
    }
}
