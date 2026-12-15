using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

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
/// </remarks>
public sealed partial class NativeBridgeDispatcher(NativeBridgeTarget target, ILogger<NativeBridgeDispatcher> logger)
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
            return Error("bad_request", "The request is too large.");
        }
        NativeBridgeRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(request, NativeBridgeJsonContext.Default.NativeBridgeRequest);
        }
        catch (JsonException)
        {
            return Error("bad_request", "The request is not valid JSON.");
        }
        if (parsed?.Key is not { } key || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key), _key))
        {
            return Error("forbidden", "The request did not come from the app's page.");
        }
        if (parsed.Method is not { Length: > 0 and <= 100 } method)
        {
            return Error("bad_request", "The request names no method.");
        }
        try
        {
            switch (method)
            {
                case "getConnection":
                    return Result(await target.GetConnectionAsync(ct), NativeBridgeJsonContext.Default.NativeConnection);
                case "openExternal":
                    await target.OpenExternalAsync(Args(parsed.Args, NativeBridgeJsonContext.Default.OpenExternalArgs), ct);
                    return Result<string?>(null, NativeBridgeJsonContext.Default.String);
                default:
                    return Error("unknown_method", "The app does not know this method.");
            }
        }
        catch (NativeBridgeException e)
        {
            return Error(e.Code, e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error("cancelled", "The app is closing.");
        }
#pragma warning disable CA1031 // The page must get an answer whatever failed; the type is logged, the message is not (it could hold data).
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, method, e.GetType().FullName);
            return Error("internal_error", "The native call failed.");
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static T Args<T>(JsonElement? args, JsonTypeInfo<T> type)
    {
        try
        {
            return args is { ValueKind: JsonValueKind.Object } element && element.Deserialize(type) is { } value
                ? value
                : throw new NativeBridgeException("invalid_argument", "The method needs an arguments object.");
        }
        catch (JsonException)
        {
            throw new NativeBridgeException("invalid_argument", "The arguments do not match the method.");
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
