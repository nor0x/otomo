#if ANDROID || IOS
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;
using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace Otomo.App;

/// <summary>
/// The camera QR scanner on Android and iOS (spec 21 §6.3, NA-07), behind <see cref="IQrCodeScanner"/>: ZXing.Net.Maui's
/// camera view on a modal page. It asks for the camera permission first. A denied permission, no window, the Cancel
/// button, the back button or <c>ct</c> give null (cancellation throws, as the other scanners do). The first QR code with
/// usable text (<see cref="ScannedText"/>) ends the scan. One scan at a time: a second call while one is open gives null.
/// The scanned text is never logged (D16); the SPA's <c>/connect</c> parses it.
/// </summary>
public sealed partial class ZxingQrCodeScanner(ILogger<ZxingQrCodeScanner> logger) : IQrCodeScanner
{
    private int _open;

    public async Task<string?> ScanAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
        {
            LogBusy(logger);
            return null;
        }
        try
        {
            if (!await MainThread.InvokeOnMainThreadAsync(HasCameraPermissionAsync).ConfigureAwait(false))
            {
                LogNoPermission(logger);
                return null;
            }
            var text = await MainThread.InvokeOnMainThreadAsync(() => ShowAsync(ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            LogScanned(logger, text is not null);
            return text;
        }
        finally
        {
            Volatile.Write(ref _open, 0);
        }
    }

    private static async Task<bool> HasCameraPermissionAsync()
    {
        var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted)
        {
            status = await Permissions.RequestAsync<Permissions.Camera>();
        }
        return status == PermissionStatus.Granted;
    }

    /// <summary>On the main thread: shows the page, waits for a code or a cancel, and closes the page again.</summary>
    private static async Task<string?> ShowAsync(CancellationToken ct)
    {
        if (Application.Current?.Windows is not { Count: > 0 } windows || windows[0].Page is not { } root)
        {
            return null;
        }
        var page = new QrScanPage();
        await root.Navigation.PushModalAsync(page, animated: true);
        string? text;
        using (ct.Register(page.Cancel))
        {
            text = await page.Result;
        }
        page.StopCamera();
        if (root.Navigation.ModalStack.Count > 0 && ReferenceEquals(root.Navigation.ModalStack[^1], page))
        {
            await root.Navigation.PopModalAsync(animated: true);
        }
        page.Handler?.DisconnectHandler();
        return text;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "QR scan: a scan is already open; this one gives nothing.")]
    private static partial void LogBusy(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "QR scan: no camera permission; nothing scanned.")]
    private static partial void LogNoPermission(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "QR scan finished (a code was read: {Read}).")]
    private static partial void LogScanned(ILogger logger, bool read);
}

/// <summary>
/// The scanner's page: the camera with a hint and Cancel. Native screens are plain MAUI controls in English, like the
/// embedded server's screens (spec 21 §9.1 NA-05).
/// </summary>
internal sealed class QrScanPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CameraBarcodeReaderView _camera;

    public QrScanPage()
    {
        Title = "Scan a pairing code";
        BackgroundColor = Colors.Black;
        _camera = new CameraBarcodeReaderView
        {
            Options = new BarcodeReaderOptions { Formats = BarcodeFormat.QrCode, AutoRotate = true, Multiple = false },
            IsDetecting = true,
        };
        _camera.BarcodesDetected += OnBarcodesDetected;
        var hint = new Label
        {
            Text = "Point the camera at the QR code of a pairing link (Settings → Devices & pairing on the server).",
            TextColor = Colors.White,
            HorizontalTextAlignment = TextAlignment.Center,
            Margin = new Thickness(16, 12),
        };
        var cancel = new Button { Text = "Cancel", Margin = new Thickness(16, 0, 16, 24) };
        cancel.Clicked += (_, _) => Cancel();
        var layout = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto) },
        };
        layout.Add(_camera, 0, 0);
        layout.Add(hint, 0, 1);
        layout.Add(cancel, 0, 2);
        Content = layout;
    }

    /// <summary>The scanned text, or null when the user cancelled.</summary>
    public Task<string?> Result => _result.Task;

    public void Cancel() => _result.TrySetResult(null);

    public void StopCamera()
    {
        _camera.BarcodesDetected -= OnBarcodesDetected;
        _camera.IsDetecting = false;
    }

    // Raised off the main thread for every decoded frame; codes without usable text are skipped and the scan goes on.
    private void OnBarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        var text = ScannedText.FirstUsable(e.Results.Where(r => r.Format == BarcodeFormat.QrCode).Select(r => r.Value));
        if (text is not null)
        {
            _result.TrySetResult(text);
        }
    }

    // The back button (Android) cancels; the scanner closes the page itself.
    protected override bool OnBackButtonPressed()
    {
        Cancel();
        return true;
    }

    protected override void OnDisappearing()
    {
        Cancel();
        base.OnDisappearing();
    }
}
#endif
