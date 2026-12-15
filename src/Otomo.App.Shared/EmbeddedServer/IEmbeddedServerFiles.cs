namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>The files the embedded server manager keeps in the app-data folder (spec 21 §4, §5.4).</summary>
public interface IEmbeddedServerFiles
{
    /// <summary>Creates the folder if it is missing, readable only by the user where the platform has file modes.</summary>
    Task CreateDirectoryAsync(string path, CancellationToken ct);

    /// <summary>Replaces the file with <paramref name="content"/>, readable and writable only by the user (0600).</summary>
    Task WriteSecretAsync(string path, string content, CancellationToken ct);

    /// <summary>Replaces the file with <paramref name="content"/>.</summary>
    Task WriteTextAsync(string path, string content, CancellationToken ct);

    /// <summary>The file's text, or null when it does not exist.</summary>
    Task<string?> ReadTextAsync(string path, CancellationToken ct);

    /// <summary>Deletes the file; a missing file is not an error.</summary>
    Task DeleteAsync(string path, CancellationToken ct);
}
