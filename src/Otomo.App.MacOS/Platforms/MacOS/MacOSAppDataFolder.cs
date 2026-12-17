using Otomo.App.Shared.Platform;

namespace Otomo.App.MacOS;

/// <summary><c>~/Library/Application Support/otomo</c> (spec 00 §5).</summary>
internal sealed class MacOSAppDataFolder : IAppDataFolder
{
    public string Path { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "otomo");
}
