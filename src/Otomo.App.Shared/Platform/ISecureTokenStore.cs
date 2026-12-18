namespace Otomo.App.Shared.Platform;

/// <summary>
/// The platform's secure storage for device tokens (spec 21 §4, §8): the Android Keystore, the iOS Keychain, Windows'
/// data protection (<see cref="EssentialsSecureStorage"/>); on Linux the Secret Service (the head's libsecret store,
/// D41). There is never a fallback to a plain file: without secure storage every call throws
/// <see cref="SecureStorageUnavailableException"/>, and the app cannot keep a device token.
/// </summary>
public interface ISecureTokenStore
{
    /// <summary>The secret stored under <paramref name="key"/>, or null.</summary>
    /// <exception cref="SecureStorageUnavailableException">There is no usable secure storage.</exception>
    Task<string?> GetAsync(string key, CancellationToken ct);

    /// <exception cref="SecureStorageUnavailableException">There is no usable secure storage.</exception>
    Task SetAsync(string key, string value, CancellationToken ct);

    /// <exception cref="SecureStorageUnavailableException">There is no usable secure storage.</exception>
    Task RemoveAsync(string key, CancellationToken ct);
}

/// <summary>
/// The platform has no usable secure storage (Linux: no Secret Service provider, or its collection stays locked). The
/// message says why without any stored value.
/// </summary>
public sealed class SecureStorageUnavailableException : Exception
{
    public SecureStorageUnavailableException()
        : base("The secure storage is not available.")
    {
    }

    public SecureStorageUnavailableException(string message)
        : base(message)
    {
    }

    public SecureStorageUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
