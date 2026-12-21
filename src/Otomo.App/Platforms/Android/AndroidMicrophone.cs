using Android.Webkit;
using Otomo.App.Shared.WebHost;

namespace Otomo.App;

/// <summary>
/// Microphone access for voice input in the Android web view (spec 28 SP-09). The WebView denies every capture request
/// unless its <see cref="WebChromeClient"/> grants it: this client grants audio capture only to the bundled SPA and the
/// active server (<see cref="MediaCapturePolicy"/>), only after Android's own <c>RECORD_AUDIO</c> permission, and denies
/// every other resource (camera, protected media, MIDI).
/// </summary>
internal sealed class AndroidMicrophoneChromeClient(WebNavigationPolicy navigation) : WebChromeClient
{
    public override void OnPermissionRequest(PermissionRequest? request)
    {
        if (request is null)
        {
            return;
        }
        var resources = request.GetResources() ?? [];
        var audio = resources.Contains(PermissionRequest.ResourceAudioCapture);
        var other = resources.Any(r => r != PermissionRequest.ResourceAudioCapture);
        if (!MediaCapturePolicy.Allows(navigation, request.Origin?.ToString(), audio, other))
        {
            request.Deny();
            return;
        }
        _ = GrantAsync(request);
    }

    private static async Task GrantAsync(PermissionRequest request)
    {
        bool granted;
        try
        {
            // Asked once by Android; a refusal reaches the page as NotAllowedError, which the SPA explains (spec 28 §6.6).
            var status = await Permissions.CheckStatusAsync<Permissions.Microphone>();
            if (status != PermissionStatus.Granted)
            {
                status = await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.Microphone>);
            }
            granted = status == PermissionStatus.Granted;
        }
#pragma warning disable CA1031 // The page waits for an answer: any failure is a denial.
        catch (Exception)
#pragma warning restore CA1031
        {
            granted = false;
        }
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (granted)
            {
                request.Grant([PermissionRequest.ResourceAudioCapture]);
            }
            else
            {
                request.Deny();
            }
        });
    }
}
