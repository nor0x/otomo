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

/// <summary>Arguments of <c>openExternal</c>.</summary>
public sealed record OpenExternalArgs(string? Url);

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
[JsonSerializable(typeof(string))]
public sealed partial class NativeBridgeJsonContext : JsonSerializerContext;
