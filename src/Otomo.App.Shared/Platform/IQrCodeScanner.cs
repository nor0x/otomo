namespace Otomo.App.Shared.Platform;

/// <summary>Scans a QR code with the camera (pairing, spec 21 §6.3; <c>NativeBridge.scanQrCode</c>). Mobile only.</summary>
public interface IQrCodeScanner
{
    /// <summary>The scanned text, or null when the platform has no scanner or the user cancelled.</summary>
    Task<string?> ScanAsync(CancellationToken ct);
}
