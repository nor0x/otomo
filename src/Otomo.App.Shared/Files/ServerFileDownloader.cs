using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Http;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Files;

/// <summary>A file of the active server downloaded for sharing (<see cref="ServerFileDownloader"/>).</summary>
/// <param name="Path">The local file, in a folder only the user can read.</param>
/// <param name="FileName">Its name (<see cref="SafeFileNames"/>), which <paramref name="Path"/> ends with.</param>
/// <param name="ContentType">Its MIME type.</param>
/// <param name="Length">Its size in bytes.</param>
public sealed record DownloadedFile(string Path, string FileName, string ContentType, long Length);

/// <summary>
/// Downloads a file of the active connection (<c>GET /api/files/{id}?download=true</c>, with its bearer token) for a
/// <c>fileId</c> share (spec 21 §9.1, D42): the platform shares the file itself, never a link to the server.
/// </summary>
/// <remarks>
/// Each download goes into a new temporary folder that only the user can read (mode 0700 on Unix). The next download
/// deletes the earlier ones (a share sheet reads its file after the call has returned), and so does
/// <see cref="Dispose"/>. The client follows no redirects and sends no cookies: the token goes to the active server and
/// nowhere else. Logs and errors carry the HTTP status and the server's error code, never the URL, the token or the name.
/// </remarks>
public sealed partial class ServerFileDownloader(HttpClient http, INativePlatform platform, ILogger<ServerFileDownloader> logger) : IDisposable
{
    /// <summary>Larger files are not downloaded for sharing.</summary>
    public const long MaxBytes = 1L << 30;

    public const string FolderPrefix = "otomo-share-";

    private readonly Lock _lock = new();
    private readonly List<string> _folders = [];

    /// <summary>The client the app downloads with: no redirects, no cookies, an hour for a slow network.</summary>
    public static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromHours(1) };

    /// <summary><c>{baseUrl}/api/files/{id}?download=true</c>, keeping a path prefix of the base URL.</summary>
    public static Uri FileUrl(string baseUrl, Guid fileId) =>
        new UriBuilder(ServerAnswers.Api(baseUrl, $"/api/files/{fileId:D}")) { Query = "download=true" }.Uri;

    public async Task<DownloadedFile> DownloadAsync(NativeConnection connection, Guid fileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        DeleteEarlierDownloads();

        using var request = new HttpRequestMessage(HttpMethod.Get, FileUrl(connection.BaseUrl, fileId));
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
            throw Failed("The server could not be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            LogTimedOut(logger);
            throw Failed("The download took too long.");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = ServerAnswers.ProblemErrorCode(await ServerAnswers.ReadBodyAsync(response, ct).ConfigureAwait(false));
                LogRefused(logger, status, errorCode);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new NativeBridgeException(NativeBridgeErrorCodes.NotFound, "The file does not exist on the server.");
                }
                throw Failed(errorCode is null
                    ? $"The server refused the download (HTTP {status})."
                    : $"The server refused the download: {errorCode} (HTTP {status}).");
            }
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw TooLarge();
            }

            var headers = response.Content.Headers;
            var fileName = SafeFileNames.From(headers.ContentDisposition?.FileNameStar ?? Unquote(headers.ContentDisposition?.FileName));
            var contentType = headers.ContentType?.MediaType is { Length: > 0 } type && MediaTypeHeaderValue.TryParse(type, out _)
                ? type
                : FileContentTypes.FromFileName(fileName);

            var folder = Directory.CreateTempSubdirectory(FolderPrefix).FullName;
            lock (_lock)
            {
                _folders.Add(folder);
            }
            var path = Path.Combine(folder, fileName);
            try
            {
                var length = await CopyAsync(response, path, ct).ConfigureAwait(false);
                return new DownloadedFile(path, fileName, contentType, length);
            }
            catch
            {
                Delete(folder);
                throw;
            }
        }
    }

    /// <summary>Deletes <paramref name="file"/> and its folder (after it was saved elsewhere).</summary>
    public void Delete(DownloadedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (Path.GetDirectoryName(file.Path) is { } folder)
        {
            Delete(folder);
        }
    }

    public void Dispose() => DeleteEarlierDownloads();

    private async Task<long> CopyAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        await using var target = new FileStream(path, options);
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[81920];
        long length = 0;
        int read;
        try
        {
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                length += read;
                if (length > MaxBytes)
                {
                    throw TooLarge();
                }
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException e)
        {
            LogUnreachable(logger, e.HttpRequestError);
            throw Failed("The download broke off.");
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            LogBrokeOff(logger);
            throw Failed("The download broke off.");
        }
        return length;
    }

    private void DeleteEarlierDownloads()
    {
        string[] folders;
        lock (_lock)
        {
            folders = [.. _folders];
            _folders.Clear();
        }
        foreach (var folder in folders)
        {
            Delete(folder);
        }
    }

    private void Delete(string folder)
    {
        lock (_lock)
        {
            _folders.Remove(folder);
        }
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Still open elsewhere (a share target reading it): the system's temporary folder cleanup takes it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string? Unquote(string? value) => value is { Length: >= 2 } && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private NativeBridgeException TooLarge()
    {
        LogTooLarge(logger);
        return Failed("The file is larger than 1 GiB and cannot be shared from the app.");
    }

    private static NativeBridgeException Failed(string message) => new(NativeBridgeErrorCodes.DownloadFailed, message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File download: the server could not be reached ({Error})")]
    private static partial void LogUnreachable(ILogger logger, HttpRequestError error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File download: no answer from the server in time")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File download: the connection broke off")]
    private static partial void LogBrokeOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File download refused: HTTP {Status}, error code {ErrorCode}")]
    private static partial void LogRefused(ILogger logger, int status, string? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File download: the file is larger than the limit for sharing")]
    private static partial void LogTooLarge(ILogger logger);
}
