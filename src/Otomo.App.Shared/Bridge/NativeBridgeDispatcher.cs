using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Lifecycle;

namespace Otomo.App.Shared.Bridge;

/// <summary>
/// Runs JS → .NET calls for every web host: parses <c>{"method", "args"}</c>, calls <see cref="NativeBridgeTarget"/>
/// and answers <c>{"result": …}</c> or <c>{"error": {"code", "message"}}</c>. It never throws, so the page's Promise
/// always settles. Requests are untrusted input (D16).
/// </summary>
/// <remarks>
/// Every request must carry <see cref="Key"/>, which only the injected script knows (it is a constant inside the
/// script's closure, never on <c>window</c>). Some web views (WebKitGTK) offer their message handler to every frame and
/// do not say which frame sent a message, so without the key a sandboxed artifact or port preview in a frame could ask
/// for the connection's token.
/// <para>
/// While the app is not unlocked (<see cref="AppLock"/>: starting, in the background or behind the lock screen), the
/// methods in <see cref="RefusedWhileLocked"/> answer <c>locked</c>: they act on profiles, show the platform's UI or
/// change the lock. Reading the connection, notifications and the badge go on, so the SPA can resync behind the lock
/// (NA-09, D43).
/// </para>
/// </remarks>
public sealed partial class NativeBridgeDispatcher(NativeBridgeTarget target, ILogger<NativeBridgeDispatcher> logger, AppLock? appLock = null)
{
    /// <summary>Requests are small; files go through <c>pickAndUploadFiles</c>, never as base64 (spec 21 §5.3).</summary>
    public const int MaxRequestLength = 1024 * 1024;

    private readonly byte[] _key = Encoding.ASCII.GetBytes(Base64Url(RandomNumberGenerator.GetBytes(32)));

    /// <summary>The bridge key for <see cref="WebHost.NativeHostScript.Build"/>: random per app run, never logged or stored.</summary>
    public string Key => Encoding.ASCII.GetString(_key);

    public async Task<string> DispatchAsync(string request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Length > MaxRequestLength)
        {
            return Error(NativeBridgeErrorCodes.BadRequest, "The request is too large.");
        }
        NativeBridgeRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(request, NativeBridgeJsonContext.Default.NativeBridgeRequest);
        }
        catch (JsonException)
        {
            return Error(NativeBridgeErrorCodes.BadRequest, "The request is not valid JSON.");
        }
        if (parsed?.Key is not { } key || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key), _key))
        {
            return Error(NativeBridgeErrorCodes.Forbidden, "The request did not come from the app's page.");
        }
        if (parsed.Method is not { Length: > 0 and <= 100 } method)
        {
            return Error(NativeBridgeErrorCodes.BadRequest, "The request names no method.");
        }
        if (appLock is { State: not AppLockState.Unlocked } && RefusedWhileLocked.Contains(method))
        {
            return Error(NativeBridgeErrorCodes.Locked, "The app is locked.");
        }
        try
        {
            switch (method)
            {
                case "getConnection":
                    return Result(await target.GetConnectionAsync(ct), NativeBridgeJsonContext.Default.NativeConnection);
                case "openExternal":
                    await target.OpenExternalAsync(Args(parsed.Args, Json.OpenExternalArgs), ct);
                    return Void();
                case "listProfiles":
                    return Result(await target.ListProfilesAsync(ct), Json.IReadOnlyListNativeServerProfile);
                case "addProfileByPairing":
                    return Result(await target.AddProfileByPairingAsync(Args(parsed.Args, Json.AddProfileByPairingArgs), ct), Json.NativeServerProfile);
                case "switchProfile":
                    await target.SwitchProfileAsync(Args(parsed.Args, Json.ProfileIdArgs), ct);
                    return Void();
                case "removeProfile":
                    await target.RemoveProfileAsync(Args(parsed.Args, Json.ProfileIdArgs), ct);
                    return Void();
                case "scanQrCode":
                    return Result(await target.ScanQrCodeAsync(ct), Json.String);
                case "notify":
                    await target.NotifyAsync(Args(parsed.Args, Json.NotifyArgs), ct);
                    return Void();
                case "setBadgeCount":
                    await target.SetBadgeCountAsync(Args(parsed.Args, Json.SetBadgeCountArgs), ct);
                    return Void();
                case "setThemeColor":
                    await target.SetThemeColorAsync(Args(parsed.Args, Json.SetThemeColorArgs), ct);
                    return Void();
                case "pickAndUploadFiles":
                    return Result(await target.PickAndUploadFilesAsync(Args(parsed.Args, Json.PickAndUploadFilesArgs), ct), Json.IReadOnlyListNativeFileDto);
                case "share":
                    await target.ShareAsync(Args(parsed.Args, Json.ShareArgs), ct);
                    return Void();
                case "getAppLock":
                    return Result(await target.GetAppLockAsync(ct), Json.AppLockSetting);
                case "setAppLock":
                    await target.SetAppLockAsync(Args(parsed.Args, Json.SetAppLockArgs), ct);
                    return Void();
                case "getDesktopSettings":
                    return Result(await target.GetDesktopSettingsAsync(ct), Json.DesktopSettingsState);
                case "setDesktopSettings":
                    return Result(await target.SetDesktopSettingsAsync(Args(parsed.Args, Json.SetDesktopSettingsArgs), ct), Json.DesktopSettingsState);
                case "getAppUpdate":
                    return Result(await target.GetAppUpdateAsync(ct), Json.AppUpdateState);
                case "checkForAppUpdate":
                    return Result(await target.CheckForAppUpdateAsync(ct), Json.AppUpdateState);
                case "setAppUpdateAutomatic":
                    return Result(await target.SetAppUpdateAutomaticAsync(Args(parsed.Args, Json.SetAppUpdateAutomaticArgs), ct), Json.AppUpdateState);
                case "applyAppUpdate":
                    await target.ApplyAppUpdateAsync(ct);
                    return Void();
                default:
                    return Error(NativeBridgeErrorCodes.UnknownMethod, "The app does not know this method.");
            }
        }
        catch (NativeBridgeException e)
        {
            return Error(e.Code, e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error(NativeBridgeErrorCodes.Cancelled, "The app is closing.");
        }
#pragma warning disable CA1031 // The page must get an answer whatever failed; the type is logged, the message is not (it could hold data).
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, method, e.GetType().FullName);
            return Error(NativeBridgeErrorCodes.InternalError, "The native call failed.");
        }
    }

    /// <summary>The methods the dispatcher knows: every <c>NativeBridge</c> method that <c>maui-bridge.ts</c> forwards (spec 19 §5.6).</summary>
    public static IReadOnlyList<string> Methods { get; } =
    [
        "getConnection", "listProfiles", "addProfileByPairing", "switchProfile", "removeProfile", "scanQrCode",
        "notify", "setBadgeCount", "setThemeColor", "pickAndUploadFiles", "share", "openExternal", "getAppLock", "setAppLock",
        "getDesktopSettings", "setDesktopSettings", "getAppUpdate", "checkForAppUpdate", "setAppUpdateAutomatic", "applyAppUpdate",
    ];

    /// <summary>The methods that answer <c>locked</c> while the app is not unlocked (D43).</summary>
    public static IReadOnlySet<string> RefusedWhileLocked { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "addProfileByPairing", "switchProfile", "removeProfile", "scanQrCode", "pickAndUploadFiles", "share", "openExternal", "setAppLock", "setDesktopSettings",
        "checkForAppUpdate", "setAppUpdateAutomatic", "applyAppUpdate",
    };

    private static NativeBridgeJsonContext Json => NativeBridgeJsonContext.Default;

    private static string Void() => Result<string?>(null, Json.String);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static T Args<T>(JsonElement? args, JsonTypeInfo<T> type)
    {
        try
        {
            return args is { ValueKind: JsonValueKind.Object } element && element.Deserialize(type) is { } value
                ? value
                : throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument, "The method needs an arguments object.");
        }
        catch (JsonException)
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument, "The arguments do not match the method.");
        }
    }

    private static string Result<T>(T value, JsonTypeInfo<T> type)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("result");
            JsonSerializer.Serialize(writer, value, type);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Error(string code, string message)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error");
            JsonSerializer.Serialize(writer, new NativeBridgeError(code, message), NativeBridgeJsonContext.Default.NativeBridgeError);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Native bridge call {Method} failed with {ExceptionType}")]
    private static partial void LogFailed(ILogger logger, string method, string? exceptionType);
}
