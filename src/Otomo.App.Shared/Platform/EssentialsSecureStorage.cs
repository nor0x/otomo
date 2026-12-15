namespace Otomo.App.Shared.Platform;

/// <summary>
/// <see cref="ISecureTokenStore"/> over MAUI Essentials' <c>SecureStorage</c> (Android Keystore, iOS Keychain, Windows
/// data protection): the default for every head that does not register its own (spec 21 §9.1, NA-07). A failure of
/// the platform store becomes <see cref="SecureStorageUnavailableException"/>, which names only the exception's type.
/// </summary>
public sealed class EssentialsSecureStorage(ISecureStorage storage) : ISecureTokenStore
{
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await storage.GetAsync(key).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Unavailable(e);
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await storage.SetAsync(key, value).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw Unavailable(e);
        }
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            storage.Remove(key);
            return Task.CompletedTask;
        }
        catch (Exception e)
        {
            throw Unavailable(e);
        }
    }

    // The platform's exception messages do not contain stored values, but only the type is passed on.
    private static SecureStorageUnavailableException Unavailable(Exception e) =>
        new($"The platform's secure storage failed ({e.GetType().Name}).", e);
}
