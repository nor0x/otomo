using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Http;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Profiles;

/// <summary>The calls the profile store makes to a server it pairs with (spec 03 §5.6).</summary>
public interface IServerPairingClient
{
    /// <summary>
    /// <c>POST {baseUrl}/api/devices/pair</c>; the device token the server issued. Failures are
    /// <see cref="NativeBridgeErrorCodes.PairingFailed"/>.
    /// </summary>
    Task<PairedDevice> PairAsync(string baseUrl, string code, string deviceName, CancellationToken ct);

    /// <summary><c>DELETE {baseUrl}/api/devices/{deviceId}</c> with the device's own token, best effort; true if the server confirmed.</summary>
    Task<bool> RevokeAsync(string baseUrl, string token, Guid deviceId, CancellationToken ct);
}

/// <summary>
/// <see cref="IServerPairingClient"/> over <see cref="HttpClient"/>. Requests go only to the URL the user entered: the
/// client follows no redirects and keeps no cookies (<see cref="CreateHttpClient"/>), and certificates are checked as
/// usual. The answer is untrusted (D16): only a well-formed <c>otd_</c> token and a device GUID are accepted, bodies are
/// read up to 64 KiB, and of a refusal only the HTTP status and the Problem Details' <c>errorCode</c> are passed on.
/// Neither the code nor the token is ever logged.
/// </summary>
public sealed partial class ServerPairingClient(HttpClient http, INativePlatform platform, ILogger<ServerPairingClient> logger) : IServerPairingClient
{
    public static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The client the app pairs with: no redirects, no cookies, 30 s per request.</summary>
    public static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The server's <c>DevicePlatform</c> for a <see cref="NativePlatformNames"/> value.</summary>
    public static string ServerPlatform(string platformName) => platformName switch
    {
        NativePlatformNames.Windows => "Windows",
        NativePlatformNames.MacOS => "MacOS",
        NativePlatformNames.Linux => "Linux",
        NativePlatformNames.IOS => "IOS",
        NativePlatformNames.Android => "Android",
        _ => throw new ArgumentOutOfRangeException(nameof(platformName), "Unknown platform."),
    };

    public async Task<PairedDevice> PairAsync(string baseUrl, string code, string deviceName, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new PairRequestBody(code, deviceName, ServerPlatform(platform.Name)), ServerProfilesJsonContext.Default.PairRequestBody);
        using var request = new HttpRequestMessage(HttpMethod.Post, ServerAnswers.Api(baseUrl, "/api/devices/pair"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        // An anonymous POST needs the CSRF header (spec 03 §5.5).
        request.Headers.Add("X-Otomo-Client", platform.Name);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        var answer = await ServerAnswers.ReadBodyAsync(response, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            var errorCode = ServerAnswers.ProblemErrorCode(answer);
            LogRefused(logger, status, errorCode);
            throw Failed(errorCode is null
                ? $"The server refused the pairing (HTTP {status})."
                : $"The server refused the pairing: {errorCode} (HTTP {status}).");
        }
        return ParseDevice(answer) ?? throw UnexpectedAnswer(status);
    }

    public async Task<bool> RevokeAsync(string baseUrl, string token, Guid deviceId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RevokeTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Delete, ServerAnswers.Api(baseUrl, $"/api/devices/{deviceId:D}"));
        request.Headers.Add("X-Otomo-Client", platform.Name);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            LogRevoked(logger, (int)response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException e)
        {
            LogRevokeUnreachable(logger, e.HttpRequestError);
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogRevokeUnreachable(logger, HttpRequestError.Unknown);
            return false;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            LogUnreachable(logger, e.HttpRequestError);
            throw Failed(e.HttpRequestError == HttpRequestError.SecureConnectionError
                ? "The server's certificate was not accepted."
                : "The server could not be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            LogTimedOut(logger);
            throw Failed("The server did not answer in time.");
        }
    }

    private static PairedDevice? ParseDevice(byte[]? body)
    {
        if (body is null)
        {
            return null;
        }
        try
        {
            var device = JsonSerializer.Deserialize(body, ServerProfilesJsonContext.Default.PairResponseBody);
            return device is { DeviceId: { } id, Token: { } token } && id != Guid.Empty && DeviceToken().IsMatch(token)
                ? new PairedDevice(id, token)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private NativeBridgeException UnexpectedAnswer(int status)
    {
        LogUnexpectedAnswer(logger, status);
        return Failed("The server's answer was not a device token.");
    }

    private static NativeBridgeException Failed(string message) => new(NativeBridgeErrorCodes.PairingFailed, message);

    /// <summary><c>otd_</c> + 32 random bytes, base64url (spec 03 §5.5).</summary>
    [GeneratedRegex("^otd_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceToken();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pairing: the server could not be reached ({Error})")]
    private static partial void LogUnreachable(ILogger logger, HttpRequestError error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pairing: no answer from the server in time")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pairing refused: HTTP {Status}, error code {ErrorCode}")]
    private static partial void LogRefused(ILogger logger, int status, string? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pairing: HTTP {Status} without a device token in the answer")]
    private static partial void LogUnexpectedAnswer(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Revoking the device on the server: HTTP {Status}")]
    private static partial void LogRevoked(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revoking the device: the server could not be reached ({Error})")]
    private static partial void LogRevokeUnreachable(ILogger logger, HttpRequestError error);
}
