using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

internal sealed class LinuxPlatform : INativePlatform
{
    public string Name => NativePlatformNames.Linux;
}
