using System.Text.Json;
using Otomo.App.Shared.EmbeddedServer;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="ILocalPreferences"/> as one JSON object of strings in a file, for a desktop head without MAUI Essentials
/// (Linux: <c>&lt;appdata&gt;/preferences.json</c>, D41). The file is replaced as a whole through a new 0600 file, so a
/// crash leaves the old or the new content; an unreadable file counts as empty. Never holds a secret.
/// </summary>
public sealed class JsonFilePreferences(string path, IEmbeddedServerFiles files) : ILocalPreferences, IDisposable
{
    public const string FileName = "preferences.json";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return (await ReadAsync(ct).ConfigureAwait(false)).GetValueOrDefault(key);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return ChangeAsync(values => values[key] = value, ct);
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return ChangeAsync(values => values.Remove(key), ct);
    }

    public void Dispose() => _gate.Dispose();

    private async Task ChangeAsync(Action<Dictionary<string, string>> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var values = await ReadAsync(ct).ConfigureAwait(false);
            change(values);
            await files.CreateDirectoryAsync(System.IO.Path.GetDirectoryName(Path)!, ct).ConfigureAwait(false);
            await files.WriteSecretAsync(Path, JsonSerializer.Serialize(values, PreferencesJsonContext.Default.DictionaryStringString), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> ReadAsync(CancellationToken ct)
    {
        var json = await files.ReadTextAsync(Path, ct).ConfigureAwait(false);
        if (json is null)
        {
            return new(StringComparer.Ordinal);
        }
        try
        {
            var values = JsonSerializer.Deserialize(json, PreferencesJsonContext.Default.DictionaryStringString);
            return values is null ? new(StringComparer.Ordinal) : new(values, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class PreferencesJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
