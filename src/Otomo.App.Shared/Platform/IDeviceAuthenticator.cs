namespace Otomo.App.Shared.Platform;

/// <summary>
/// Asks the user to prove they own the device with its biometrics or its PIN, pattern or passcode, for the app lock
/// (glossary; spec 21 §6.6, D43). MAUI Essentials has no such API: Android uses the platform's <c>BiometricPrompt</c>
/// and iOS <c>LocalAuthentication</c>; platforms without an implementation get <see cref="NoDeviceAuthenticator"/>.
/// </summary>
public interface IDeviceAuthenticator
{
    /// <summary>
    /// Whether <see cref="AuthenticateAsync"/> can work now: the platform has the API and the device has a credential
    /// (a PIN, pattern, passcode or enrolled biometrics).
    /// </summary>
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>Shows the platform's prompt with <paramref name="reason"/> (English, no user data) and reports how it ended.</summary>
    Task<DeviceAuthenticationResult> AuthenticateAsync(string reason, CancellationToken ct);
}

/// <summary>How a <see cref="IDeviceAuthenticator.AuthenticateAsync"/> prompt ended.</summary>
public enum DeviceAuthenticationResult
{
    /// <summary>The user proved they own the device.</summary>
    Succeeded,

    /// <summary>The user dismissed the prompt (or the system dismissed it, such as for another app).</summary>
    Cancelled,

    /// <summary>The prompt could not finish: too many attempts, the app was not in the foreground, or another error.</summary>
    Failed,

    /// <summary>The device has no credential or the platform no API (any more).</summary>
    Unavailable,
}
