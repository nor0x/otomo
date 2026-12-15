using System.Text.Json.Serialization;

namespace Otomo.App.Shared.Profiles;

/// <summary>Whether a server profile is the desktop's embedded server or a paired remote server (spec 21 §4).</summary>
public enum ServerProfileKind
{
    Embedded,
    Remote,
}

/// <summary>
/// A saved server profile (glossary; spec 21 §4) as the app keeps it in its preferences. Never holds the device token,
/// which is in secure storage under <see cref="ServerProfileStore.TokenKey"/>. The embedded server's profile
/// <c>local</c> is not stored: it exists on desktop while the embedded server manager is registered.
/// </summary>
/// <param name="Id">A UUIDv7, or <c>local</c>.</param>
/// <param name="Name">The name the user gave it (one line, 1–100 characters).</param>
/// <param name="Kind">Always <see cref="ServerProfileKind.Remote"/> for a stored profile.</param>
/// <param name="BaseUrl">The server's base URL: scheme, host, port and an optional path prefix, without a trailing slash.</param>
/// <param name="DeviceId">The <c>Device</c> the server created when the app paired (spec 03 §5.6); revoked on remove.</param>
/// <param name="CreatedAt">When the app first paired with the server.</param>
/// <param name="LastUsedAt">When the profile last became active.</param>
public sealed record ServerProfile(
    string Id,
    string Name,
    ServerProfileKind Kind,
    string BaseUrl,
    Guid? DeviceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

/// <summary>What the preference <see cref="ServerProfileStore.PreferencesKey"/> holds: the remote profiles and the active one.</summary>
/// <param name="Version">The format's version, <see cref="CurrentVersion"/>.</param>
/// <param name="Active">The profile that was active last: a remote profile's ID, <c>local</c>, or null.</param>
/// <param name="Profiles">The remote profiles.</param>
internal sealed record StoredProfiles(int Version, string? Active, IReadOnlyList<ServerProfile> Profiles)
{
    public const int CurrentVersion = 1;

    public static StoredProfiles Empty { get; } = new(CurrentVersion, null, []);
}

/// <summary>The device token the server returns from <c>POST /api/devices/pair</c> (spec 03 §5.6). Never logged.</summary>
public sealed record PairedDevice(Guid DeviceId, string Token)
{
    // The token is a secret: keep it out of logs and debugger strings.
    public override string ToString() => $"PairedDevice {{ DeviceId = {DeviceId} }}";
}

/// <summary>Which profile <see cref="ServerProfileStore"/> made active.</summary>
public enum ActiveProfileKind
{
    /// <summary>No profile (mobile without a paired server): the SPA opens <c>/connect</c>.</summary>
    None,

    /// <summary>The embedded server (desktop): the app starts it, or reconnects to one kept running.</summary>
    Local,

    /// <summary>A paired remote server: <see cref="ActiveConnection"/> is set.</summary>
    Remote,
}

/// <summary>The active profile changed (switch, pairing, removing the active profile): the app loads the SPA again.</summary>
public sealed class ActiveProfileChangedEventArgs(ActiveProfileKind kind, string? profileId) : EventArgs
{
    public ActiveProfileKind Kind { get; } = kind;

    public string? ProfileId { get; } = profileId;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(StoredProfiles))]
[JsonSerializable(typeof(PairRequestBody))]
[JsonSerializable(typeof(PairResponseBody))]
internal sealed partial class ServerProfilesJsonContext : JsonSerializerContext;

/// <summary>The body of <c>POST /api/devices/pair</c> (the server's <c>PairRequest</c>; <c>platform</c> as its enum name).</summary>
internal sealed record PairRequestBody(string Code, string DeviceName, string Platform);

/// <summary>The answer of <c>POST /api/devices/pair</c> (the server's <c>DeviceTokenDto</c>), unchecked.</summary>
internal sealed record PairResponseBody(Guid? DeviceId, string? Token);
