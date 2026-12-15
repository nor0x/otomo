using Otomo.App.Shared.Platform;

namespace Otomo.App;

internal sealed class WindowsPlatform : INativePlatform
{
    public string Name => NativePlatformNames.Windows;
}
