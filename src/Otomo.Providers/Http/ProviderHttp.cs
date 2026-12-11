using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Otomo.Core.Entities;

namespace Otomo.Providers.Http;

/// <summary>What the HTTP layer saw of the last failed provider response within one model call attempt.</summary>
public sealed class ProviderCallCapture
{
    public HttpStatusCode? Status { get; set; }
    public TimeSpan? RetryAfter { get; set; }

    /// <summary>The error body (first 8 KB), used to classify errors. Never logged.</summary>
    public string? ErrorBody { get; set; }
}

/// <summary>
/// Lets the retry layer see <c>Retry-After</c> and error bodies whatever SDK made the call: the retry layer
/// begins a capture, <see cref="ResponseCaptureHandler"/> fills it in.
/// </summary>
public static class ProviderCallScope
{
    private static readonly AsyncLocal<ProviderCallCapture?> CurrentCapture = new();

    public static ProviderCallCapture? Current => CurrentCapture.Value;

    public static ProviderCallCapture Begin()
    {
        var capture = new ProviderCallCapture();
        CurrentCapture.Value = capture;
        return capture;
    }
}

/// <summary>Records status, <c>Retry-After</c> and body of failed responses into <see cref="ProviderCallScope.Current"/>.</summary>
public sealed class ResponseCaptureHandler(TimeProvider time) : DelegatingHandler
{
    private const int MaxBodyChars = 8192;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var capture = ProviderCallScope.Current;
        if (capture is not null && !response.IsSuccessStatusCode)
        {
            capture.Status = response.StatusCode;
            capture.RetryAfter = ParseRetryAfter(response.Headers.RetryAfter, response.Headers.Date ?? time.GetUtcNow());
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            capture.ErrorBody = body.Length > MaxBodyChars ? body[..MaxBodyChars] : body;
        }
        return response;
    }

    /// <summary>The delay a <c>Retry-After</c> header asks for; a date is measured from <paramref name="now"/>.</summary>
    public static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset? now)
    {
        if (header?.Delta is { } delta)
        {
            return delta;
        }
        if (header?.Date is { } date && now is not null)
        {
            var wait = date - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }
}

/// <summary>Creates the HTTP clients adapters use: the shared handler pipeline, the request timeout and per-connection headers.</summary>
public sealed class ProviderHttpClients(IHttpClientFactory factory, IOptions<ProviderOptions> options)
{
    public const string ClientName = "otomo-providers";

    public HttpClient Create(ProviderConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var client = factory.CreateClient(ClientName);
        client.Timeout = options.Value.RequestTimeout;
        foreach (var (name, value) in connection.ExtraHeaders)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }
        return client;
    }

    public TimeSpan Timeout => options.Value.RequestTimeout;
}

/// <summary>A non-success response of a plain HTTP call (discovery), carrying what the classifier needs.</summary>
public sealed class ProviderHttpException : HttpRequestException
{
    public ProviderHttpException(HttpStatusCode status, string? body, TimeSpan? retryAfter)
        : base($"The provider answered {(int)status} {status}.", null, status)
    {
        Body = body;
        RetryAfter = retryAfter;
    }

    public ProviderHttpException() { }

    public ProviderHttpException(string message) : base(message) { }

    public ProviderHttpException(string message, Exception innerException) : base(message, innerException) { }

    public string? Body { get; }
    public TimeSpan? RetryAfter { get; }
}

public static class ProviderHttpExtensions
{
    /// <summary>Sends a request and parses a JSON response; throws <see cref="ProviderHttpException"/> on non-success.</summary>
    public static async Task<JsonDocument> SendForJsonAsync(this HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new ProviderHttpException(response.StatusCode, body.Length > 8192 ? body[..8192] : body,
                ResponseCaptureHandler.ParseRetryAfter(response.Headers.RetryAfter, response.Headers.Date));
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    public static Task<JsonDocument> GetJsonAsync(this HttpClient client, Uri uri, CancellationToken ct) =>
        client.SendForJsonAsync(new HttpRequestMessage(HttpMethod.Get, uri), ct);

    public static string? GetStringOrNull(this JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static int? GetIntOrNull(this JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : null;
}
