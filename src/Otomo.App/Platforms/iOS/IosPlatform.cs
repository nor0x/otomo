using Otomo.App.Shared.Platform;

namespace Otomo.App;

internal sealed class IosPlatform : INativePlatform
{
    public string Name => NativePlatformNames.IOS;
}
