using Otomo.App.Shared.Platform;

namespace Otomo.App.MacOS;

internal sealed class MacOSPlatform : INativePlatform
{
    public string Name => NativePlatformNames.MacOS;
}
