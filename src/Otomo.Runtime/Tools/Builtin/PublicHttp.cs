using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Otomo.Core;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>Resolves host names for <see cref="PublicHttpFetcher"/>; replaceable in tests (DNS-rebinding cases).</summary>
public interface IHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

public sealed class DnsHostResolver : IHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        IPAddress.TryParse(host, out var ip) ? Task.FromResult(new[] { ip }) : Dns.GetHostAddressesAsync(host, ct);
}

/// <summary>A destination the server must not connect to (SSRF guard).</summary>
public sealed class BlockedDestinationException(string message) : Exception(message);

/// <summary>A fetched http(s) response body, read up to the size limit.</summary>
/// <param name="FinalUri">The URL after redirects.</param>
/// <param name="StatusCode">The HTTP status.</param>
/// <param name="MediaType">The response's media type, <c>application/octet-stream</c> when it has none.</param>
/// <param name="Charset">The declared character set.</param>
/// <param name="Body">The body.</param>
public sealed record FetchedContent(Uri FinalUri, int StatusCode, string MediaType, string? Charset, byte[] Body)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>
/// The server's outbound http(s) client for content named by agents and users (<c>web_fetch</c>, knowledge "Add URL").
/// The address is checked after DNS resolution on every connection, also after redirects, so private, loopback, link-local
/// and metadata destinations stay unreachable unless <c>Otomo:Runtime:WebFetch:AllowPrivateNetworks</c> is set. A name that
/// resolves to any private address is refused (DNS rebinding), and the checked addresses are the ones connected to.
/// </summary>
public sealed class PublicHttpFetcher : IDisposable
{
    public const int MaxRedirects = 5;

    private readonly HttpClient _http;
    private readonly TimeProvider _time;

    public PublicHttpFetcher(IOptions<RuntimeOptions> options, IHostResolver resolver, TimeProvider time)
        : this(options, resolver, time, IsPrivate)
    {
    }

    /// <summary>Tests pass their own notion of "private" to reach a local test server as if it were public.</summary>
    internal PublicHttpFetcher(IOptions<RuntimeOptions> options, IHostResolver resolver, TimeProvider time, Func<IPAddress, bool> isPrivate)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(resolver);
        _time = time;
        var allowPrivate = options.Value.WebFetch.AllowPrivateNetworks;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // a proxy would connect for us and bypass the address check
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = MaxRedirects,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, ct) => ConnectAsync(context.DnsEndPoint, resolver, allowPrivate, isPrivate, ct),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("otomo", "1.0"));
    }

    /// <summary>
    /// GETs <paramref name="uri"/>. Throws <see cref="OtomoException"/> <c>invalid_url</c>, <c>blocked_destination</c>,
    /// <c>response_too_large</c>, <c>fetch_timeout</c> or <c>fetch_failed</c>.
    /// </summary>
    public async Task<FetchedContent> GetAsync(Uri uri, long maxBytes, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!IsHttpUrl(uri))
        {
            throw new OtomoException("invalid_url", "Only absolute http and https URLs can be fetched.");
        }
        using var timer = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var body = await ReadLimitedAsync(response.Content, maxBytes, linked.Token)
                ?? throw new OtomoException("response_too_large", $"The response is larger than {maxBytes} bytes.");
            var type = response.Content.Headers.ContentType;
            return new FetchedContent(response.RequestMessage?.RequestUri ?? uri, (int)response.StatusCode,
                type?.MediaType ?? "application/octet-stream", type?.CharSet, body);
        }
        catch (HttpRequestException ex) when (FindBlocked(ex) is { } blocked)
        {
            throw new OtomoException("blocked_destination", blocked.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OtomoException("fetch_timeout", $"The request took longer than {timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException ex)
        {
            throw new OtomoException("fetch_failed", ex.Message, 422, ex);
        }
    }

    public static bool IsHttpUrl(Uri uri) =>
        uri is { IsAbsoluteUri: true } && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public void Dispose() => _http.Dispose();

    /// <summary>Private, loopback, link-local and other non-public addresses (also IPv4-mapped IPv6).</summary>
    public static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || b[0] == 127
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // carrier-grade NAT
                || (b[0] == 169 && b[1] == 254)                 // link-local (cloud metadata)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19))  // benchmarking
                || b[0] >= 224;                                 // multicast and reserved
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || (b[0] & 0xFE) == 0xFC                        // unique local fc00::/7
                || address.IsIPv6Teredo || address.IsIPv4MappedToIPv6;
        }
        return true;
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, IHostResolver resolver, bool allowPrivate, Func<IPAddress, bool> isPrivate, CancellationToken ct)
    {
        var addresses = await resolver.ResolveAsync(endpoint.Host, ct);
        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"The host {endpoint.Host} could not be resolved.");
        }
        // Any private answer blocks the host: a name that resolves to both kinds is a rebinding attempt.
        if (!allowPrivate && addresses.FirstOrDefault(isPrivate) is { } blocked)
        {
            throw new BlockedDestinationException($"{endpoint.Host} resolves to {blocked}, a private or local address; only public addresses can be fetched.");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Connect to exactly the addresses that were checked: no second lookup that could answer differently.
            await socket.ConnectAsync(addresses, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static BlockedDestinationException? FindBlocked(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is BlockedDestinationException blocked)
            {
                return blocked;
            }
        }
        return null;
    }

    /// <summary>The body, or null when it exceeds <paramref name="maxBytes"/>.</summary>
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return null;
        }
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
