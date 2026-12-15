using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Files;

/// <summary>
/// Uploads picked files to the active connection's <c>POST /api/files</c> with its bearer token (spec 21 §5.3, §8),
/// streaming them from disk: file contents never pass through the web view. Platform-neutral, so every head uses it.
/// </summary>
/// <remarks>
/// The client must not follow redirects (<see cref="CreateHttpClient"/>): a file goes to the active server and nowhere
/// else. Logs carry the HTTP status and the server's error code, never the URL, the token or file names.
/// </remarks>
public sealed partial class ServerFileUploader(HttpClient http, INativePlatform platform, ILogger<ServerFileUploader> logger)
{
    /// <summary>The <c>origin</c> form field: files the user attaches to a chat message (spec 02 <c>FileOrigin</c>).</summary>
    public const string Origin = "ChatUpload";

    /// <summary>Bodies of the server's answers are small; anything longer is not read.</summary>
    private const int MaxResponseBytes = 64 * 1024;

    /// <summary>
    /// The client the app uploads with. <see cref="HttpClientHandler"/> is the platform's native handler on Android
    /// and iOS. Large uploads over a slow network take long; a connection that stalls fails after an hour.
    /// </summary>
    public static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromHours(1) };

    /// <summary>The upload URL of the server at <paramref name="baseUrl"/>: <c>{baseUrl}/api/files</c>, keeping a path prefix.</summary>
    public static Uri FilesUrl(string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var url = new Uri(baseUrl, UriKind.Absolute);
        var builder = new UriBuilder(url) { Path = url.AbsolutePath.TrimEnd('/') + "/api/files", Query = "", Fragment = "" };
        return builder.Uri;
    }

    public async Task<NativeFileDto> UploadAsync(NativeConnection connection, PickedFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(file);
        var contentType = file.ContentType is { Length: > 0 } known && MediaTypeHeaderValue.TryParse(known, out var parsed)
            ? parsed
            : new MediaTypeHeaderValue(FileContentTypes.FromFileName(file.FileName));

        await using var stream = await file.OpenReadAsync(ct).ConfigureAwait(false);
        using var form = new MultipartFormDataContent();
        var part = new StreamContent(stream);
        part.Headers.ContentType = contentType;
        form.Add(part, "file", Path.GetFileName(file.FileName));
        form.Add(new StringContent(Origin), "origin");

        using var request = new HttpRequestMessage(HttpMethod.Post, FilesUrl(connection.BaseUrl)) { Content = form };
        request.Headers.Add("X-Otomo-Client", platform.Name);
        if (connection.Token is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            LogUnreachable(logger, e.HttpRequestError);
            throw new NativeBridgeException(NativeBridgeErrorCodes.UploadFailed, "The server could not be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            LogTimedOut(logger);
            throw new NativeBridgeException(NativeBridgeErrorCodes.UploadFailed, "The upload took too long.");
        }

        using (response)
        {
            var body = await ReadBodyAsync(response, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = ProblemErrorCode(body);
                LogRefused(logger, status, errorCode);
                throw new NativeBridgeException(NativeBridgeErrorCodes.UploadFailed, errorCode is null
                    ? $"The server refused the upload (HTTP {status})."
                    : $"The server refused the upload: {errorCode} (HTTP {status}).");
            }
            return ParseFile(body) ?? throw UnexpectedAnswer(status);
        }
    }

    private NativeBridgeException UnexpectedAnswer(int status)
    {
        LogUnexpectedAnswer(logger, status);
        return new NativeBridgeException(NativeBridgeErrorCodes.UploadFailed, "The server's answer to the upload was not a file.");
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return null;
        }
        await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaxResponseBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await content.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false)) > 0)
        {
            length += read;
        }
        return length > MaxResponseBytes ? null : buffer[..length];
    }

    private static NativeFileDto? ParseFile(byte[]? body)
    {
        if (body is null)
        {
            return null;
        }
        try
        {
            var file = JsonSerializer.Deserialize(body, NativeBridgeJsonContext.Default.NativeFileDto);
            // Required members can be missing from JSON without an error: check them here.
            return file is { FileName: not null, MimeType: not null, Origin: not null } && file.Id != Guid.Empty ? file : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The server's <c>errorCode</c> (spec 00 Problem Details) if it is a short code; the server's other text stays out.</summary>
    private static string? ProblemErrorCode(byte[]? body)
    {
        if (body is null)
        {
            return null;
        }
        try
        {
            var code = JsonSerializer.Deserialize(body, NativeBridgeJsonContext.Default.ServerProblem)?.ErrorCode;
            return code is { Length: > 0 and <= 64 } && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.') ? code : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "File upload: the server could not be reached ({Error})")]
    private static partial void LogUnreachable(ILogger logger, HttpRequestError error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File upload: no answer from the server in time")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File upload refused: HTTP {Status}, error code {ErrorCode}")]
    private static partial void LogRefused(ILogger logger, int status, string? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File upload: HTTP {Status} without a file in the answer")]
    private static partial void LogUnexpectedAnswer(ILogger logger, int status);
}
