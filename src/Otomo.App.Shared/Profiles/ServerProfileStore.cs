using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Profiles;

/// <summary>
/// The native app's server profiles (glossary; spec 21 §4, §6.2, §6.3; NA-07, D41) over the platform's preferences
/// (<see cref="ILocalPreferences"/>: the profiles and the last active one, never a token) and secure storage
/// (<see cref="ISecureTokenStore"/>: each device token under <c>otomo.profile.&lt;id&gt;.token</c>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Desktop has the profile <c>local</c>, the embedded server (<see cref="ILocalServerControl"/>); it is not
/// stored and cannot be removed. Mobile has only paired profiles.</item>
/// <item>Pairing (<see cref="AddByPairingAsync"/>) checks the URL rule (<see cref="PairingUrlRule"/>) and that secure
/// storage works before it asks the server, stores the token, then the profile, and switches to it. Pairing again
/// with the same base URL renews that profile's token.</item>
/// <item>Making a remote profile active releases the embedded server (it stops, or one the user keeps running is
/// left running), then sets <see cref="ActiveConnection"/>; making <c>local</c> active clears it until the embedded
/// server runs again. Either way <see cref="ActiveProfileChanged"/> tells the page to load the SPA again, whose
/// Content-Security-Policy and navigation rule follow the new connection (D38).</item>
/// <item>At startup (<see cref="ActivateStartupProfileAsync"/>) the last active profile wins: a remote one whose token
/// can be read becomes the active connection without starting the embedded server (spec 21 §6.2).</item>
/// </list>
/// Tokens never reach a log, an exception message or the preferences.
/// </remarks>
public sealed partial class ServerProfileStore : IServerProfiles, IDisposable
{
    /// <summary>The preference that holds <see cref="StoredProfiles"/> as JSON.</summary>
    public const string PreferencesKey = "otomo.profiles";

    /// <summary>The embedded server's profile (glossary: server profile).</summary>
    public const string LocalProfileId = "local";

    /// <summary>The local profile's name; the SPA shows its own, translated label for it.</summary>
    public const string LocalProfileName = "This computer";

    public const int MaxNameLength = 100;

    // Read once before pairing: an unusable secure storage fails here, before the server issues a token.
    private const string ProbeKey = "otomo.secure-storage.probe";

    private readonly ILocalPreferences _preferences;
    private readonly ISecureTokenStore _tokens;
    private readonly IServerPairingClient _pairing;
    private readonly ActiveConnection _connection;
    private readonly INativePlatform _platform;
    private readonly TimeProvider _time;
    private readonly ILogger<ServerProfileStore> _logger;
    private readonly ILocalServerControl? _local;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ServerProfileStore(ILocalPreferences preferences, ISecureTokenStore tokens, IServerPairingClient pairing,
        ActiveConnection connection, INativePlatform platform, TimeProvider time, ILogger<ServerProfileStore> logger,
        ILocalServerControl? local = null)
    {
        _preferences = preferences;
        _tokens = tokens;
        _pairing = pairing;
        _connection = connection;
        _platform = platform;
        _time = time;
        _logger = logger;
        _local = local;
    }

    /// <summary>Raised after the active profile changed, on any thread: the page loads the SPA again.</summary>
    public event EventHandler<ActiveProfileChangedEventArgs>? ActiveProfileChanged;

    /// <summary>The secure-storage key of a profile's device token (spec 21 §4).</summary>
    public static string TokenKey(string profileId) => $"otomo.profile.{profileId}.token";

    /// <summary>
    /// Chooses the profile the app starts with (spec 21 §6.2): the last active remote profile when its token can be
    /// read, which becomes the active connection; otherwise <c>local</c> on desktop and none on mobile.
    /// </summary>
    public async Task<ActiveProfileKind> ActivateStartupProfileAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(ct).ConfigureAwait(false);
            if (state.Active is { } id && id != LocalProfileId && Find(state, id) is { } profile)
            {
                var token = await TryReadTokenAsync(profile.Id, ct).ConfigureAwait(false);
                if (token is not null)
                {
                    // Nothing has started the embedded server yet, so there is nothing to release.
                    _connection.Set(new NativeConnection(profile.BaseUrl, token, profile.Id));
                    await SaveAsync(Touch(state, profile.Id), ct).ConfigureAwait(false);
                    LogStartupRemote(_logger, profile.Id);
                    return ActiveProfileKind.Remote;
                }
                LogStartupTokenMissing(_logger, profile.Id);
            }
            return _local is null ? ActiveProfileKind.None : ActiveProfileKind.Local;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<NativeServerProfile>> ListAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(ct).ConfigureAwait(false);
            var list = new List<NativeServerProfile>();
            if (_local is not null)
            {
                list.Add(new NativeServerProfile(LocalProfileId, LocalProfileName, _local.BaseUrl?.GetLeftPart(UriPartial.Authority) ?? "", IsLocal: true));
            }
            list.AddRange(state.Profiles
                .OrderByDescending(p => p.LastUsedAt ?? p.CreatedAt)
                .Select(p => new NativeServerProfile(p.Id, p.Name, p.BaseUrl, IsLocal: false)));
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NativeServerProfile> AddByPairingAsync(Uri baseUrl, string code, string name, bool allowPrivateHttp, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(name);
        switch (PairingUrlRule.Classify(baseUrl))
        {
            case PairingUrlKind.Refused:
                throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument,
                    "addProfileByPairing takes http only for this device or an address on a private network; use https.");
            case PairingUrlKind.PrivateHttp when !allowPrivateHttp:
                throw new NativeBridgeException(NativeBridgeErrorCodes.ConfirmationRequired,
                    "The connection to this private address is not encrypted; the user must confirm it (allowPrivateHttp).");
        }

        ActiveProfileChangedEventArgs changed;
        ServerProfile profile;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureSecureStorageAsync(ct).ConfigureAwait(false);
            var url = PairingUrlRule.BaseUrl(baseUrl);
            var state = await LoadAsync(ct).ConfigureAwait(false);
            var existing = state.Profiles.FirstOrDefault(p => p.BaseUrl == url);

            var device = await _pairing.PairAsync(url, code, DeviceName(), ct).ConfigureAwait(false);
            var id = existing?.Id ?? Guid.CreateVersion7().ToString("D");
            try
            {
                await _tokens.SetAsync(TokenKey(id), device.Token, ct).ConfigureAwait(false);
            }
            catch (SecureStorageUnavailableException e)
            {
                // The token cannot be kept: give it back rather than leave a live device nobody holds.
                LogTokenNotStored(_logger, e.Message);
                await _pairing.RevokeAsync(url, device.Token, device.DeviceId, CancellationToken.None).ConfigureAwait(false);
                throw StorageUnavailable(e);
            }
            if (existing?.DeviceId is { } previous && previous != device.DeviceId)
            {
                // Pairing again renews the token; the old device's token is gone from this app, so end it on the server.
                await _pairing.RevokeAsync(url, device.Token, previous, ct).ConfigureAwait(false);
            }

            var now = _time.GetUtcNow();
            profile = new ServerProfile(id, name, ServerProfileKind.Remote, url, device.DeviceId, existing?.CreatedAt ?? now, now);
            var profiles = state.Profiles.Where(p => p.Id != id).Append(profile).ToList();
            await SaveAsync(state with { Active = id, Profiles = profiles }, ct).ConfigureAwait(false);
            LogPaired(_logger, id, existing is not null);
            changed = await ActivateRemoteAsync(profile, device.Token, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        ActiveProfileChanged?.Invoke(this, changed);
        return new NativeServerProfile(profile.Id, profile.Name, profile.BaseUrl, IsLocal: false);
    }

    public async Task SwitchAsync(string profileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profileId);
        ActiveProfileChangedEventArgs changed;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(ct).ConfigureAwait(false);
            if (profileId == LocalProfileId && _local is not null)
            {
                await SaveAsync(state with { Active = LocalProfileId }, ct).ConfigureAwait(false);
                // The embedded server sets the connection again once it runs (the page starts it).
                _connection.Clear();
                changed = new ActiveProfileChangedEventArgs(ActiveProfileKind.Local, LocalProfileId);
            }
            else
            {
                var profile = Find(state, profileId) ?? throw NotFound();
                string? token;
                try
                {
                    token = await _tokens.GetAsync(TokenKey(profile.Id), ct).ConfigureAwait(false);
                }
                catch (SecureStorageUnavailableException e)
                {
                    throw StorageUnavailable(e);
                }
                if (token is null)
                {
                    throw new NativeBridgeException(NativeBridgeErrorCodes.NotFound, "This server profile has no device token any more; pair it again.");
                }
                await SaveAsync(Touch(state with { Active = profile.Id }, profile.Id), ct).ConfigureAwait(false);
                changed = await ActivateRemoteAsync(profile, token, ct).ConfigureAwait(false);
            }
            LogSwitched(_logger, profileId);
        }
        finally
        {
            _gate.Release();
        }
        ActiveProfileChanged?.Invoke(this, changed);
    }

    public async Task RemoveAsync(string profileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profileId);
        if (profileId == LocalProfileId && _local is not null)
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument, "The profile of this computer cannot be removed.");
        }
        ActiveProfileChangedEventArgs? changed = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(ct).ConfigureAwait(false);
            var profile = Find(state, profileId) ?? throw NotFound();
            var key = TokenKey(profile.Id);
            var token = await TryReadTokenAsync(profile.Id, ct).ConfigureAwait(false);
            if (token is not null && profile.DeviceId is { } deviceId)
            {
                // Best effort: the server may be gone; the profile is removed here either way.
                await _pairing.RevokeAsync(profile.BaseUrl, token, deviceId, ct).ConfigureAwait(false);
            }
            try
            {
                await _tokens.RemoveAsync(key, ct).ConfigureAwait(false);
            }
            catch (SecureStorageUnavailableException e)
            {
                LogTokenNotRemoved(_logger, profile.Id, e.Message);
            }

            var wasActive = state.Active == profile.Id;
            var next = state with
            {
                Active = wasActive ? (_local is null ? null : LocalProfileId) : state.Active,
                Profiles = [.. state.Profiles.Where(p => p.Id != profile.Id)],
            };
            await SaveAsync(next, ct).ConfigureAwait(false);
            LogRemoved(_logger, profile.Id);
            if (wasActive || _connection.Current?.ProfileId == profile.Id)
            {
                _connection.Clear();
                changed = _local is null
                    ? new ActiveProfileChangedEventArgs(ActiveProfileKind.None, null)
                    : new ActiveProfileChangedEventArgs(ActiveProfileKind.Local, LocalProfileId);
            }
        }
        finally
        {
            _gate.Release();
        }
        if (changed is not null)
        {
            ActiveProfileChanged?.Invoke(this, changed);
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Releases the embedded server, then makes <paramref name="profile"/> the active connection. Holds the gate.</summary>
    private async Task<ActiveProfileChangedEventArgs> ActivateRemoteAsync(ServerProfile profile, string token, CancellationToken ct)
    {
        if (_local is not null)
        {
            await _local.ReleaseAsync(ct).ConfigureAwait(false);
        }
        _connection.Set(new NativeConnection(profile.BaseUrl, token, profile.Id));
        return new ActiveProfileChangedEventArgs(ActiveProfileKind.Remote, profile.Id);
    }

    private async Task EnsureSecureStorageAsync(CancellationToken ct)
    {
        try
        {
            await _tokens.GetAsync(ProbeKey, ct).ConfigureAwait(false);
        }
        catch (SecureStorageUnavailableException e)
        {
            LogStorageUnavailable(_logger, e.Message);
            throw StorageUnavailable(e);
        }
    }

    private async Task<string?> TryReadTokenAsync(string profileId, CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(TokenKey(profileId), ct).ConfigureAwait(false);
        }
        catch (SecureStorageUnavailableException e)
        {
            LogTokenNotRead(_logger, profileId, e.Message);
            return null;
        }
    }

    private async Task<StoredProfiles> LoadAsync(CancellationToken ct)
    {
        var json = await _preferences.GetAsync(PreferencesKey, ct).ConfigureAwait(false);
        if (json is null)
        {
            return StoredProfiles.Empty;
        }
        StoredProfiles? stored;
        try
        {
            stored = JsonSerializer.Deserialize(json, ServerProfilesJsonContext.Default.StoredProfiles);
        }
        catch (JsonException)
        {
            stored = null;
        }
        if (stored is null)
        {
            LogPreferencesIgnored(_logger);
            return StoredProfiles.Empty;
        }
        // The preferences are the app's own, but are read like any input: entries that break a rule are dropped.
        var profiles = (stored.Profiles ?? []).Where(IsValid).DistinctBy(p => p.Id).ToList();
        var active = stored.Active == LocalProfileId || profiles.Any(p => p.Id == stored.Active) ? stored.Active : null;
        return new StoredProfiles(StoredProfiles.CurrentVersion, active, profiles);
    }

    private Task SaveAsync(StoredProfiles state, CancellationToken ct) =>
        _preferences.SetAsync(PreferencesKey, JsonSerializer.Serialize(state, ServerProfilesJsonContext.Default.StoredProfiles), ct);

    private StoredProfiles Touch(StoredProfiles state, string profileId)
    {
        var now = _time.GetUtcNow();
        return state with { Profiles = [.. state.Profiles.Select(p => p.Id == profileId ? p with { LastUsedAt = now } : p)] };
    }

    private static ServerProfile? Find(StoredProfiles state, string profileId) => state.Profiles.FirstOrDefault(p => p.Id == profileId);

    private static bool IsValid(ServerProfile? p) =>
        p is { Id: not null, Name: not null, BaseUrl: not null }
        && p.Kind == ServerProfileKind.Remote
        && p.Id != LocalProfileId
        && ProfileId().IsMatch(p.Id)
        && p.Name.Length is > 0 and <= MaxNameLength
        && Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var url)
        && PairingUrlRule.Classify(url) != PairingUrlKind.Refused
        && PairingUrlRule.BaseUrl(url) == p.BaseUrl;

    /// <summary>The platform's device name as the server takes it: one line of 1–100 characters.</summary>
    private string DeviceName()
    {
        string? name;
        try
        {
            name = _platform.DeviceName;
        }
        catch (InvalidOperationException)
        {
            name = null;
        }
        name = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return name.Length == 0 ? "otomo app" : name[..Math.Min(name.Length, MaxNameLength)].Trim();
    }

    private static NativeBridgeException NotFound() => new(NativeBridgeErrorCodes.NotFound, "There is no server profile with this ID.");

    private static NativeBridgeException StorageUnavailable(SecureStorageUnavailableException e) =>
        new(NativeBridgeErrorCodes.Unsupported, $"The app cannot keep a device token on this system: {e.Message}");

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileId();

    [LoggerMessage(Level = LogLevel.Information, Message = "Paired with a server: profile {ProfileId} (renewed: {Renewed})")]
    private static partial void LogPaired(ILogger logger, string profileId, bool renewed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Switched to the server profile {ProfileId}")]
    private static partial void LogSwitched(ILogger logger, string profileId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the server profile {ProfileId}")]
    private static partial void LogRemoved(ILogger logger, string profileId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Starting with the server profile {ProfileId}")]
    private static partial void LogStartupRemote(ILogger logger, string profileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The device token of the last active server profile {ProfileId} could not be read; starting without it")]
    private static partial void LogStartupTokenMissing(ILogger logger, string profileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secure storage is not available: {Reason}")]
    private static partial void LogStorageUnavailable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The device token could not be stored ({Reason}); the device is revoked on the server")]
    private static partial void LogTokenNotStored(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The device token of profile {ProfileId} could not be read: {Reason}")]
    private static partial void LogTokenNotRead(ILogger logger, string profileId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The device token of profile {ProfileId} could not be removed from the secure storage: {Reason}")]
    private static partial void LogTokenNotRemoved(ILogger logger, string profileId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The saved server profiles could not be read; starting with none")]
    private static partial void LogPreferencesIgnored(ILogger logger);
}
