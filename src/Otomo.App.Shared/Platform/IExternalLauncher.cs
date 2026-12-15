namespace Otomo.App.Shared.Platform;

/// <summary>Opens a URL outside the app, in the system's browser or mail program (spec 21 §8, <c>NativeBridge.openExternal</c>).</summary>
public interface IExternalLauncher
{
    /// <summary>Opens <paramref name="url"/>, an <c>http</c>, <c>https</c> or <c>mailto</c> URL the caller has checked.</summary>
    Task OpenAsync(Uri url, CancellationToken ct);
}
