namespace Otomo.App.Shared.Platform;

/// <summary>
/// The platform app-data folder of a desktop head (spec 00 §5): <c>%LOCALAPPDATA%\otomo</c>,
/// <c>~/Library/Application Support/otomo</c>, <c>$XDG_DATA_HOME/otomo</c>. The embedded server's data folder and the
/// app's own files (<c>embedded.token</c>, <c>embedded.json</c>, <c>desktop.json</c>) are there (spec 21 §4, §5.4).
/// </summary>
public interface IAppDataFolder
{
    /// <summary>The folder's absolute path; it may not exist yet.</summary>
    string Path { get; }
}
