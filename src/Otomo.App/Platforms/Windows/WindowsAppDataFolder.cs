using Otomo.App.Shared.Platform;

namespace Otomo.App;

/// <summary>
/// <c>%LOCALAPPDATA%\otomo</c> (spec 00 §5): the variable when it is set, else the known folder. In the MSIX package
/// Windows redirects writes there to the package's own copy, which the bundled server, started from the package, sees too.
/// </summary>
internal sealed class WindowsAppDataFolder : IAppDataFolder
{
    public string Path { get; } = System.IO.Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local
            ? local
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "otomo");
}
