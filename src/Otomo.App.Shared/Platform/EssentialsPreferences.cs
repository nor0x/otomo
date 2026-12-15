namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="ILocalPreferences"/> over MAUI Essentials' <c>Preferences</c> (Android <c>SharedPreferences</c>, iOS
/// <c>NSUserDefaults</c>, Windows app settings) in the container <see cref="SharedName"/>. The default for every head that
/// does not register its own (spec 21 §9.1, NA-07); the GTK4 head has no Essentials and registers
/// <see cref="JsonFilePreferences"/>.
/// </summary>
public sealed class EssentialsPreferences(IPreferences preferences) : ILocalPreferences
{
    public const string SharedName = "otomo";

    public Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(preferences.Get<string?>(key, null, SharedName));
    }

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        preferences.Set(key, value, SharedName);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        preferences.Remove(key, SharedName);
        return Task.CompletedTask;
    }
}
