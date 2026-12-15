namespace Otomo.App.Shared.Platform;

/// <summary>
/// The app's own small settings on this device (spec 21 §4: MAUI Essentials <c>Preferences</c> or the backend's
/// equivalent). Never a secret: tokens go to <see cref="ISecureTokenStore"/>. Android, iOS and Windows use
/// <see cref="EssentialsPreferences"/>; the Linux head a JSON file in its app-data folder (<see cref="JsonFilePreferences"/>).
/// </summary>
public interface ILocalPreferences
{
    /// <summary>The value stored under <paramref name="key"/>, or null.</summary>
    Task<string?> GetAsync(string key, CancellationToken ct);

    Task SetAsync(string key, string value, CancellationToken ct);

    Task RemoveAsync(string key, CancellationToken ct);
}
