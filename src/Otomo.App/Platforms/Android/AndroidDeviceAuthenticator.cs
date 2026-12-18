using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.OS;
using Java.Lang;
using Otomo.App.Shared.Platform;

namespace Otomo.App;

/// <summary>
/// The app lock's prompt on Android (spec 21 §6.6, D43): the platform's <c>BiometricPrompt</c>, which accepts the
/// user's biometrics or the device's PIN, pattern or password. No package: AndroidX.Biometric is not a dependency of
/// MAUI, and the platform API covers Android 10 (API 29) and newer. Older devices (the app runs from API 24) get no
/// app lock: there the prompt cannot fall back to the device credential.
/// </summary>
public sealed class AndroidDeviceAuthenticator : IDeviceAuthenticator
{
    public Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            return Task.FromResult(false);
        }
        // A PIN, pattern or password is set: the prompt can always fall back to it, also without enrolled biometrics.
        var keyguard = Android.App.Application.Context.GetSystemService(Context.KeyguardService) as KeyguardManager;
        return Task.FromResult(keyguard?.IsDeviceSecure == true);
    }

    public async Task<DeviceAuthenticationResult> AuthenticateAsync(string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
        {
            return DeviceAuthenticationResult.Unavailable;
        }
        return await MainThread.InvokeOnMainThreadAsync(() => OperatingSystem.IsAndroidVersionAtLeast(29)
            ? Prompt(reason, ct)
            : Task.FromResult(DeviceAuthenticationResult.Unavailable)).ConfigureAwait(false);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static Task<DeviceAuthenticationResult> Prompt(string reason, CancellationToken ct)
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is not { } activity)
        {
            return Task.FromResult(DeviceAuthenticationResult.Failed);
        }
        var builder = new BiometricPrompt.Builder(activity).SetTitle(reason);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            builder.SetAllowedAuthenticators((int)(BiometricManagerAuthenticators.BiometricWeak | BiometricManagerAuthenticators.DeviceCredential));
        }
        else
        {
#pragma warning disable CA1422 // Android 10 only: its way to allow the device credential (replaced by SetAllowedAuthenticators in 11).
            builder.SetDeviceCredentialAllowed(true);
#pragma warning restore CA1422
        }
        var prompt = builder.Build();
        var callback = new Callback();
        var signal = new CancellationSignal();
        var registration = ct.Register(signal.Cancel);
        _ = callback.Result.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        prompt.Authenticate(signal, activity.MainExecutor!, callback);
        return callback.Result;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private sealed class Callback : BiometricPrompt.AuthenticationCallback
    {
        private readonly TaskCompletionSource<DeviceAuthenticationResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DeviceAuthenticationResult> Result => _result.Task;

        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result) =>
            _result.TrySetResult(DeviceAuthenticationResult.Succeeded);

        // A biometric that did not match: the prompt stays and the user tries again or uses the PIN.
        public override void OnAuthenticationFailed()
        {
        }

        public override void OnAuthenticationError(BiometricErrorCode errorCode, ICharSequence? errString) =>
            _result.TrySetResult(errorCode switch
            {
                BiometricErrorCode.UserCanceled or BiometricErrorCode.Canceled => DeviceAuthenticationResult.Cancelled,
                BiometricErrorCode.NoDeviceCredential or BiometricErrorCode.HwNotPresent => DeviceAuthenticationResult.Unavailable,
                _ => DeviceAuthenticationResult.Failed,
            });
    }
}
