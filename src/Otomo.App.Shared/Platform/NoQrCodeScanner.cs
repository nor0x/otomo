namespace Otomo.App.Shared.Platform;

/// <summary>
/// For a platform without a QR scanner: always null (spec 19 §5.6: "mobile only; null if unsupported"). The desktop
/// heads use it; Android and iOS until NA-07 brings their scanners.
/// </summary>
public sealed class NoQrCodeScanner : IQrCodeScanner
{
    public Task<string?> ScanAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<string?>(null);
    }
}
