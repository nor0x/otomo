using Otomo.App.Shared.Platform;

namespace Otomo.App;

internal sealed class AndroidPlatform : INativePlatform
{
    public string Name => NativePlatformNames.Android;
}
