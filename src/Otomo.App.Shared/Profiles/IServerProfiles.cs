using Otomo.App.Shared.Bridge;

namespace Otomo.App.Shared.Profiles;

/// <summary>
/// The saved server profiles (glossary) as the bridge's profile methods use them (spec 19 §5.6, spec 21 §4, §6.3).
/// The arguments' shape is checked by the bridge; <see cref="ServerProfileStore"/> implements it over the platform's
/// preferences and secure storage (NA-07).
/// </summary>
public interface IServerProfiles
{
    Task<IReadOnlyList<NativeServerProfile>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Pairs with the server at <paramref name="baseUrl"/> (<c>POST /api/devices/pair</c>), stores the profile and its
    /// device token, and switches to it. <c>http</c> only to loopback, or to a private address with
    /// <paramref name="allowPrivateHttp"/> (<see cref="NativeBridgeErrorCodes.ConfirmationRequired"/> without it).
    /// </summary>
    Task<NativeServerProfile> AddByPairingAsync(Uri baseUrl, string code, string name, bool allowPrivateHttp, CancellationToken ct);

    /// <summary>Makes the profile active and reloads the app; <see cref="NativeBridgeErrorCodes.NotFound"/> for an unknown ID.</summary>
    Task SwitchAsync(string profileId, CancellationToken ct);

    /// <summary>Removes the profile and its token; <see cref="NativeBridgeErrorCodes.NotFound"/> for an unknown ID.</summary>
    Task RemoveAsync(string profileId, CancellationToken ct);
}
