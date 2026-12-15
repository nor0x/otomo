using System.Net;
using System.Net.Http.Headers;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// <see cref="IEmbeddedServerClient"/> over <see cref="HttpClient"/>. Use <see cref="CreateHttpClient"/>: no proxy (the
/// server is on loopback), no redirects, no cookies, short timeouts.
/// </summary>
public sealed class EmbeddedServerClient(HttpClient http) : IEmbeddedServerClient
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
    })
    {
        Timeout = RequestTimeout,
    };

    public Task<bool> IsReadyAsync(Uri baseUrl, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, baseUrl, "health/ready", token: null, r => r.IsSuccessStatusCode, ct);

    public Task<bool> AcceptsTokenAsync(Uri baseUrl, string token, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, baseUrl, "api/me", token, r => r.StatusCode == HttpStatusCode.OK, ct);

    public Task<bool> RequestShutdownAsync(Uri baseUrl, string token, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, baseUrl, "api/internal/shutdown", token, r => r.IsSuccessStatusCode, ct);

    private async Task<bool> SendAsync(HttpMethod method, Uri baseUrl, string path, string? token,
        Func<HttpResponseMessage, bool> accepted, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        using var request = new HttpRequestMessage(method, new Uri(baseUrl, path));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return accepted(response);
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // The client's timeout.
            return false;
        }
    }
}
