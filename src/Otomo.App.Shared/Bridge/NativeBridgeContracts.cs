using System.Text.Json;
using System.Text.Json.Serialization;

namespace Otomo.App.Shared.Bridge;

/// <summary>A JS → .NET call: <c>{"key": …, "method": "getConnection", "args": …}</c>, as the injected <c>invoke</c> sends it.</summary>
/// <param name="Key">The bridge key (<see cref="NativeBridgeDispatcher.Key"/>).</param>
/// <param name="Method">The TypeScript method name (<c>getConnection</c>, <c>openExternal</c>, …).</param>
/// <param name="Args">The arguments object, or null.</param>
public sealed record NativeBridgeRequest(string? Key, string? Method, JsonElement? Args);

/// <summary>Why a JS → .NET call failed; <c>invoke</c> rejects with an <c>Error</c> that carries <see cref="Code"/>.</summary>
public sealed record NativeBridgeError(string Code, string Message);

/// <summary>What <c>NativeBridge.getConnection()</c> returns (spec 19 §5.6): the active connection, or "none" (empty base URL).</summary>
/// <param name="BaseUrl">The server's base URL; empty without an active profile, which sends the SPA to <c>/connect</c>.</param>
/// <param name="Token">The bearer token for the server (device or embedded token). Never logged.</param>
/// <param name="ProfileId">The active server profile, or null.</param>
public sealed record NativeConnection(string BaseUrl, string? Token, string? ProfileId)
{
    /// <summary>No active profile (spec 21 §6.2: the SPA opens <c>/connect</c>).</summary>
    public static NativeConnection None { get; } = new("", null, null);

    // The token is a secret: keep it out of logs and debugger strings.
    public override string ToString() => $"NativeConnection {{ BaseUrl = {BaseUrl}, ProfileId = {ProfileId} }}";
}

/// <summary>A server profile as <c>NativeBridge.listProfiles()</c> returns it (TypeScript <c>ServerProfile</c>). No token.</summary>
/// <param name="Id">The profile's ID (<c>local</c> for the embedded server).</param>
/// <param name="Name">The name the user gave it.</param>
/// <param name="BaseUrl">The server's base URL.</param>
/// <param name="IsLocal">The profile is the embedded server (spec 21 §4: <c>Kind = Embedded</c>).</param>
public sealed record NativeServerProfile(string Id, string Name, string BaseUrl, bool IsLocal);

/// <summary>
/// A file the server stored, as <c>POST /api/files</c> returns it (the API's <c>FileDto</c>). The app does not
/// reference the server's projects (D2), so the shape is repeated here; <c>origin</c> stays a string.
/// </summary>
public sealed record NativeFileDto(Guid Id, string FileName, string MimeType, long SizeBytes, string Origin, DateTimeOffset CreatedAt);

/// <summary>Arguments of <c>openExternal</c>.</summary>
public sealed record OpenExternalArgs(string? Url);

/// <summary>
/// Arguments of <c>addProfileByPairing(url, code, name, { allowPrivateHttp })</c>. <paramref name="AllowPrivateHttp"/>
/// says the user confirmed an unencrypted connection to a private address (spec 21 §6.3, §9.1); absent means false.
/// </summary>
public sealed record AddProfileByPairingArgs(string? Url, string? Code, string? Name, bool? AllowPrivateHttp = null);

/// <summary>Arguments of <c>switchProfile(profileId)</c> and <c>removeProfile(profileId)</c>.</summary>
public sealed record ProfileIdArgs(string? ProfileId);

/// <summary>Arguments of <c>notify({ title, body, route? })</c>.</summary>
public sealed record NotifyArgs(string? Title, string? Body, string? Route);

/// <summary>Arguments of <c>setBadgeCount(count)</c>: <c>{ count }</c>. A fraction or a string does not parse.</summary>
public sealed record SetBadgeCountArgs(int? Count);

/// <summary>Arguments of <c>setThemeColor({ color, dark })</c>: <c>color</c> as <c>#rrggbb</c> (spec 26 §6.7).</summary>
public sealed record SetThemeColorArgs(string? Color, bool? Dark);

/// <summary>Arguments of <c>pickAndUploadFiles({ multiple, accept? })</c>.</summary>
public sealed record PickAndUploadFilesArgs(bool? Multiple, IReadOnlyList<string?>? Accept);

/// <summary>Arguments of <c>share({ title?, text?, url?, fileId? })</c>.</summary>
public sealed record ShareArgs(string? Title, string? Text, string? Url, string? FileId);

/// <summary>Arguments of <c>setAppLock(enabled)</c>: <c>{ enabled }</c> (NA-09, D43).</summary>
public sealed record SetAppLockArgs(bool? Enabled);

/// <summary>
/// Arguments of <c>setDesktopSettings({ keepServerRunning, allowOtherDevices, port, publicBaseUrl })</c> (D49): the whole
/// settings, not a change; <paramref name="PublicBaseUrl"/> may be null while other devices are not allowed.
/// </summary>
public sealed record SetDesktopSettingsArgs(bool? KeepServerRunning, bool? AllowOtherDevices, int? Port, string? PublicBaseUrl);

/// <summary>Arguments of <c>setAppUpdateAutomatic(enabled)</c>: <c>{ enabled }</c> (spec 24 §5.2).</summary>
public sealed record SetAppUpdateAutomaticArgs(bool? Enabled);

/// <summary>
/// The <c>code</c> of a <see cref="NativeBridgeError"/>; <c>maui-bridge.ts</c> has the same list
/// (<c>NativeBridgeErrorCode</c>). A new code belongs in both.
/// </summary>
public static class NativeBridgeErrorCodes
{
    /// <summary>The request is not a JSON object with a method, or is larger than <see cref="NativeBridgeDispatcher.MaxRequestLength"/>.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>The request lacks the bridge key: it did not come from the app's own page.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>The app has no such method.</summary>
    public const string UnknownMethod = "unknown_method";

    /// <summary>The arguments are missing, of the wrong type or outside the method's limits.</summary>
    public const string InvalidArgument = "invalid_argument";

    /// <summary>The app is closing.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Something failed in the app; the log has the exception's type.</summary>
    public const string InternalError = "internal_error";

    /// <summary>The named server profile does not exist.</summary>
    public const string NotFound = "not_found";

    /// <summary>The call needs an active connection (glossary) and there is none.</summary>
    public const string NotConnected = "not_connected";

    /// <summary>This platform, or this build of the app, cannot do it.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The active server refused a file upload, or could not be reached.</summary>
    public const string UploadFailed = "upload_failed";

    /// <summary>
    /// The pairing URL is <c>http</c> to a private address and the user has not confirmed the unencrypted connection;
    /// the page asks and calls again with <c>allowPrivateHttp</c> (spec 21 §6.3, NA-07).
    /// </summary>
    public const string ConfirmationRequired = "confirmation_required";

    /// <summary>The server refused the pairing (wrong or expired code, rate limit), gave no device token, or could not be reached.</summary>
    public const string PairingFailed = "pairing_failed";

    /// <summary>A file to share could not be downloaded from the active server: refused, too large, or unreachable (D42).</summary>
    public const string DownloadFailed = "download_failed";

    /// <summary>
    /// The app is behind its lock screen, or not unlocked yet (starting, in the background): the call acts on something
    /// and waits for the user (app lock, NA-09, D43).
    /// </summary>
    public const string Locked = "locked";

    /// <summary>Other devices may connect only once the owner has a password (spec 21 §5.4, NA-11, D48).</summary>
    public const string PasswordRequired = "password_required";

    /// <summary>Every code, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } =
        [BadRequest, Forbidden, UnknownMethod, InvalidArgument, Cancelled, InternalError, NotFound, NotConnected, Unsupported, UploadFailed,
         ConfirmationRequired, PairingFailed, DownloadFailed, Locked, PasswordRequired];
}

/// <summary>A failure the caller should see with its code (<c>invalid_argument</c>, …); other exceptions become <c>internal_error</c>.</summary>
public sealed class NativeBridgeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Source-generated JSON for the bridge (spec 21 §5.3): no reflection, so trimmed mobile builds work.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NativeBridgeRequest))]
[JsonSerializable(typeof(NativeBridgeError))]
[JsonSerializable(typeof(NativeConnection))]
[JsonSerializable(typeof(OpenExternalArgs))]
[JsonSerializable(typeof(AddProfileByPairingArgs))]
[JsonSerializable(typeof(ProfileIdArgs))]
[JsonSerializable(typeof(NotifyArgs))]
[JsonSerializable(typeof(SetBadgeCountArgs))]
[JsonSerializable(typeof(SetThemeColorArgs))]
[JsonSerializable(typeof(PickAndUploadFilesArgs))]
[JsonSerializable(typeof(ShareArgs))]
[JsonSerializable(typeof(SetAppLockArgs))]
[JsonSerializable(typeof(Lifecycle.AppLockSetting))]
[JsonSerializable(typeof(SetDesktopSettingsArgs))]
[JsonSerializable(typeof(EmbeddedServer.DesktopSettingsState))]
[JsonSerializable(typeof(SetAppUpdateAutomaticArgs))]
[JsonSerializable(typeof(Updates.AppUpdateState))]
[JsonSerializable(typeof(NativeServerProfile))]
[JsonSerializable(typeof(IReadOnlyList<NativeServerProfile>))]
[JsonSerializable(typeof(NativeFileDto))]
[JsonSerializable(typeof(IReadOnlyList<NativeFileDto>))]
[JsonSerializable(typeof(ServerProblem))]
[JsonSerializable(typeof(string))]
public sealed partial class NativeBridgeJsonContext : JsonSerializerContext;

/// <summary>The part of the server's Problem Details the app reads (spec 00: <c>errorCode</c>).</summary>
public sealed record ServerProblem(string? ErrorCode);
