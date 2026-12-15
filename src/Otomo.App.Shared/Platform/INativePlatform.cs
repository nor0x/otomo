namespace Otomo.App.Shared.Platform;

/// <summary>What a head tells the shared code about its platform. Each head implements it (spec 21 §5.1).</summary>
public interface INativePlatform
{
    /// <summary>The platform as the SPA's <c>NativeBridge.platform</c> names it (spec 19 §5.6), one of <see cref="NativePlatformNames"/>.</summary>
    string Name { get; }

    /// <summary>
    /// The name the server lists this device under after pairing (spec 03 §5.6: <c>deviceName</c>, 1–100 characters).
    /// The machine's name by default; a head may give a better one (Android's machine name is "localhost").
    /// </summary>
    string DeviceName => Environment.MachineName;
}
