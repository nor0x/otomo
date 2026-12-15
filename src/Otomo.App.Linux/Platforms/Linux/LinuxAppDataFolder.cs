using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

/// <summary>
/// <c>$XDG_DATA_HOME/otomo</c> (spec 00 §5); per the XDG Base Directory specification <c>~/.local/share/otomo</c> when
/// <c>XDG_DATA_HOME</c> is unset or not an absolute path.
/// </summary>
internal sealed class LinuxAppDataFolder : IAppDataFolder
{
    public string Path { get; } = Resolve(Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string Resolve(string? xdgDataHome, string home) =>
        System.IO.Path.Combine(
            !string.IsNullOrEmpty(xdgDataHome) && System.IO.Path.IsPathRooted(xdgDataHome)
                ? xdgDataHome
                : System.IO.Path.Combine(home, ".local", "share"),
            "otomo");
}
