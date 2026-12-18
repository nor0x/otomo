namespace Otomo.App.Shared.Platform;

/// <summary>Opens a local folder in the system's file manager ("Open data folder" on the error screen, spec 21 §5.4).</summary>
public interface IFolderLauncher
{
    /// <summary>Opens <paramref name="path"/>, an absolute path the app chose (never one from the page).</summary>
    Task OpenFolderAsync(string path, CancellationToken ct);
}
