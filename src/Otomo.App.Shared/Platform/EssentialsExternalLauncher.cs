using Otomo.App.Shared.Bridge;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="IExternalLauncher"/> over MAUI Essentials' <c>Launcher</c> (the system browser or mail program). The
/// default for every head that does not register its own (spec 21 §9.1, NA-08, D42); the GTK4 head has no Essentials
/// and uses GTK's launcher.
/// </summary>
public sealed class EssentialsExternalLauncher(ILauncher launcher) : IExternalLauncher
{
    public async Task OpenAsync(Uri url, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(url);
        ct.ThrowIfCancellationRequested();
        if (!await launcher.OpenAsync(url).ConfigureAwait(false))
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "No app on this device opens this kind of link.");
        }
    }
}
