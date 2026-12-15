using Otomo.App.Shared.Bridge;

namespace Otomo.App.Shared.Profiles;

/// <summary>
/// Stands in for the profile store until NA-07: a store without profiles that cannot pair. Listing gives an empty
/// list, switching and removing answer <see cref="NativeBridgeErrorCodes.NotFound"/> (there is nothing to find), and
/// pairing answers <see cref="NativeBridgeErrorCodes.Unsupported"/>.
/// </summary>
public sealed class ServerProfilesStub : IServerProfiles
{
    public Task<IReadOnlyList<NativeServerProfile>> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<NativeServerProfile>>([]);
    }

    public Task<NativeServerProfile> AddByPairingAsync(Uri baseUrl, string code, string name, CancellationToken ct) =>
        throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "Pairing comes with server profiles (spec 21 NA-07).");

    public Task SwitchAsync(string profileId, CancellationToken ct) => throw NotFound();

    public Task RemoveAsync(string profileId, CancellationToken ct) => throw NotFound();

    private static NativeBridgeException NotFound() => new(NativeBridgeErrorCodes.NotFound, "There is no server profile with this ID.");
}
