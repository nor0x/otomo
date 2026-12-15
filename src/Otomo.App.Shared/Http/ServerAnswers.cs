using System.Text.Json;
using Otomo.App.Shared.Bridge;

namespace Otomo.App.Shared.Http;

/// <summary>
/// Reading the answers of an otomo server the app talks to directly (uploads, pairing): bounded bodies and only the
/// Problem Details' short <c>errorCode</c>, never other server text. Server answers are untrusted data (D16).
/// </summary>
internal static class ServerAnswers
{
    /// <summary>Bodies of the server's answers are small; anything longer is not read.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary><c>{baseUrl}{path}</c>, keeping a path prefix of the base URL (a server behind a reverse proxy).</summary>
    public static Uri Api(string baseUrl, string path)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var url = new Uri(baseUrl, UriKind.Absolute);
        var builder = new UriBuilder(url) { Path = url.AbsolutePath.TrimEnd('/') + path, Query = "", Fragment = "" };
        return builder.Uri;
    }

    /// <summary>The body, or null when it is longer than <see cref="MaxResponseBytes"/>.</summary>
    public static async Task<byte[]?> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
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

    /// <summary>The server's <c>errorCode</c> (spec 00 Problem Details) if it is a short code; the server's other text stays out.</summary>
    public static string? ProblemErrorCode(byte[]? body)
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
}
