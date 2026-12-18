namespace Otomo.App.Shared.Platform;

/// <summary>
/// For a platform without an app lock (D43): the desktop heads, whose operating system locks the session, and any
/// head until its own <see cref="IDeviceAuthenticator"/> exists. The lock is then never offered.
/// </summary>
public sealed class NoDeviceAuthenticator : IDeviceAuthenticator
{
    public Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }

    public Task<DeviceAuthenticationResult> AuthenticateAsync(string reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DeviceAuthenticationResult.Unavailable);
    }
}
