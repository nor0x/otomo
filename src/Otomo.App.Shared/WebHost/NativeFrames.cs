using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.WebHost;

/// <summary>A frame document (or one of its files) as the host answers it.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="ContentType">The <c>Content-Type</c> to send.</param>
/// <param name="Body">The content.</param>
/// <param name="ContentSecurityPolicy">The policy to send; always starts with <see cref="NativeFrames.SandboxPolicy"/>.</param>
public sealed record NativeFrameResponse(int Status, string ContentType, byte[] Body, string ContentSecurityPolicy);

/// <summary>
/// The frame route of the native web hosts (D73): <c>&lt;bundled origin&gt;/_frame/&lt;server path&gt;</c> answers with that
/// path of the active server, fetched with the connection's bearer token. Untrusted active content (script blocks of home
/// designs, HTML artifacts) loads through it as <c>&lt;iframe sandbox="allow-scripts" src="/_frame/…"&gt;</c>: a navigation
/// response gets its own policy, where a <c>srcdoc</c> frame would inherit the SPA's (D38) and could run no script.
/// </summary>
/// <remarks>
/// <para>
/// Only the paths of <see cref="ServerPath"/> are fetched: the frame endpoint of script blocks and the files of artifact
/// versions, without a query. Every answer carries <c>Content-Security-Policy: sandbox allow-scripts</c> as its first
/// policy, so the content runs in an opaque origin even where a frame lacks the attribute or a page opens the URL, and
/// never with the bundled origin's storage or bridge (the bridge script also runs only in the top frame).
/// </para>
/// <para>
/// The client follows no redirects and sends no cookies: the token goes to the active server only. Answers larger than
/// <see cref="MaxBytes"/> are refused. Logs carry the status, never the URL or the token.
/// </para>
/// </remarks>
public sealed partial class NativeFrames(HttpClient http, ActiveConnection connection, INativePlatform platform, ILogger<NativeFrames> logger)
{
    /// <summary>The path prefix of the route on the bundled origin.</summary>
    public const string Prefix = "/_frame/";

    /// <summary>The policy every answer starts with: an opaque origin that may run scripts and nothing more.</summary>
    public const string SandboxPolicy = "sandbox allow-scripts";

    /// <summary>The largest answer passed on (artifact files are at most this big for a page to show).</summary>
    public const long MaxBytes = 32L << 20;

    /// <summary>The client of the route: no redirects, no cookies, 60 seconds.</summary>
    public static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Whether <paramref name="requestUrl"/> is on the route (allowed or not): the host answers it, never the SPA's files.</summary>
    public static bool IsFrameRequest(string requestUrl, string bundledOrigin)
    {
        ArgumentNullException.ThrowIfNull(requestUrl);
        return string.Equals(WebOrigin.OfNavigation(requestUrl), bundledOrigin, StringComparison.OrdinalIgnoreCase)
            && !requestUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// The server path a request on the route asks for, or null when the route does not serve it: only
    /// <c>/api/home/blocks/{packId}/{version}/{name}/frame</c> and <c>/api/artifacts/{id}/versions/{n}/files/{path}</c>,
    /// with no query, no <c>..</c> and no backslash.
    /// </summary>
    public static string? ServerPath(string requestUrl, string bundledOrigin)
    {
        if (!IsFrameRequest(requestUrl, bundledOrigin) || !Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri) || uri.Query.Length > 0)
        {
            return null;
        }
        // The path as sent (still escaped), so an escaped '/' or '..' cannot change what it names.
        var path = uri.AbsolutePath[(Prefix.Length - 1)..];
        if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return BlockFrame().IsMatch(path) || ArtifactFile().IsMatch(path) ? path : null;
    }

    /// <summary>Fetches <paramref name="serverPath"/> (from <see cref="ServerPath"/>) from the active server.</summary>
    public async Task<NativeFrameResponse> FetchAsync(string serverPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(serverPath);
        if (connection.Current is not { BaseUrl.Length: > 0 } current)
        {
            return Failure(503, "There is no server connection.");
        }
        // Not ServerAnswers.Api: UriBuilder would escape the already escaped path a second time.
        if (!Uri.TryCreate(current.BaseUrl, UriKind.Absolute, out var baseUrl))
        {
            return Failure(503, "There is no server connection.");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + serverPath));
        request.Headers.Add("X-Otomo-Client", platform.Name);
        if (current.Token is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                LogRefused(logger, status);
                return Failure(status is >= 400 and < 600 ? status : 502, "The server did not send this frame.");
            }
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                return Failure(502, "The frame is too large.");
            }
            var body = await ReadAsync(response.Content, ct).ConfigureAwait(false);
            if (body is null)
            {
                return Failure(502, "The frame is too large.");
            }
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var serverPolicy = response.Headers.TryGetValues("Content-Security-Policy", out var values) ? string.Join(", ", values) : null;
            return new NativeFrameResponse(status, contentType, body, Policy(serverPolicy));
        }
        catch (HttpRequestException e)
        {
            LogUnreachable(logger, e.HttpRequestError);
            return Failure(502, "The server could not be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            LogTimedOut(logger);
            return Failure(504, "The server took too long.");
        }
    }

    /// <summary>
    /// The policy of an answer: <see cref="SandboxPolicy"/>, then the server's own policies. A header with several
    /// policies (comma-separated) enforces all of them, so the server's can only narrow it.
    /// </summary>
    public static string Policy(string? serverPolicy) =>
        string.IsNullOrWhiteSpace(serverPolicy) ? SandboxPolicy : $"{SandboxPolicy}, {serverPolicy}";

    /// <summary>A plain-text answer for a frame that could not be loaded.</summary>
    public static NativeFrameResponse Failure(int status, string message) =>
        new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(message), SandboxPolicy);

    private static async Task<byte[]?> ReadAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    [GeneratedRegex(@"^/api/home/blocks/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}/[0-9]{1,9}/[a-z0-9][a-z0-9-]{0,39}/frame$")]
    private static partial Regex BlockFrame();

    [GeneratedRegex(@"^/api/artifacts/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}/versions/[0-9]{1,9}/files/[^?#]+$")]
    private static partial Regex ArtifactFile();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused a frame with status {Status}")]
    private static partial void LogRefused(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A frame could not be fetched: {Error}")]
    private static partial void LogUnreachable(ILogger logger, HttpRequestError error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A frame took too long to fetch")]
    private static partial void LogTimedOut(ILogger logger);
}
