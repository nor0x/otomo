using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Hosting;

namespace Otomo.Server.Notifications;

/// <summary>Configuration section <c>Otomo:Notifications</c>.</summary>
public sealed class NotificationOptions
{
    public const string Section = "Otomo:Notifications";

    /// <summary>VAPID <c>sub</c>: a <c>mailto:</c> or https URL the push services can contact.</summary>
    public string VapidSubject { get; set; } = "mailto:otomo@localhost";

    /// <summary>The Telegram Bot API (tests point it at a mock server).</summary>
    public string TelegramApiBaseUrl { get; set; } = "https://api.telegram.org";

    /// <summary>Notifications older than this when the dispatcher sees them are not sent externally.</summary>
    public int MaxAgeMinutes { get; set; } = 60;
}

/// <summary>What is sent: <see cref="Link"/> is absolute when <c>PublicBaseUrl</c> is set.</summary>
public sealed record OutgoingNotification(Guid Id, NotificationKind Kind, string Title, string Body, string Route, string? Link, DateTimeOffset CreatedAt);

/// <summary>The outcome per channel; <see cref="Error"/> never contains a URL or token.</summary>
public sealed record ChannelResult(string Channel, bool Ok, string? Error);

/// <summary>Sends a notification to a user's Web Push subscriptions and webhook channels (spec 15 §6.5).</summary>
public sealed class NotificationSender(
    OtomoDbContext db,
    ISecretStore secrets,
    VapidKeyStore vapid,
    IHttpClientFactory http,
    IOptions<NotificationOptions> options,
    IOptions<OtomoServerOptions> server,
    TimeProvider time,
    ILogger<NotificationSender> log)
{
    public const string HttpClientName = "notifications";

    public OutgoingNotification Outgoing(Notification n)
    {
        ArgumentNullException.ThrowIfNull(n);
        var link = server.Value.PublicBaseUrl is { Length: > 0 } baseUrl ? baseUrl.TrimEnd('/') + n.Route : null;
        return new OutgoingNotification(n.Id, n.Kind, n.Title, n.Body, n.Route, link, n.CreatedAt);
    }

    public async Task<IReadOnlyList<ChannelResult>> SendAsync(Guid userId, StoredNotificationSettings settings, OutgoingNotification message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var results = new List<ChannelResult>();
        if (settings.WebPush)
        {
            results.AddRange(await SendWebPushAsync(userId, message, ct));
        }
        foreach (var channel in settings.Channels.Where(c => c.Enabled))
        {
            results.Add(await SendChannelAsync(channel, message, ct));
        }
        return results;
    }

    private async Task<IReadOnlyList<ChannelResult>> SendWebPushAsync(Guid userId, OutgoingNotification message, CancellationToken ct)
    {
        var subscriptions = await db.PushSubscriptions.Where(s => s.UserId == userId && s.Kind == PushSubscriptionKind.WebPush).ToListAsync(ct);
        if (subscriptions.Count == 0)
        {
            return [];
        }
        var keys = await vapid.GetAsync(ct);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { message.Title, message.Body, url = message.Route, tag = message.Id }, OtomoJson.Options);
        var results = new List<ChannelResult>();
        var client = http.CreateClient(HttpClientName);
        foreach (var subscription in subscriptions)
        {
            var label = "Web Push " + Host(subscription.Endpoint);
            try
            {
                var endpoint = new Uri(subscription.Endpoint);
                var encrypted = WebPushCrypto.Encrypt(keys, options.Value.VapidSubject, endpoint, subscription.P256dh ?? "", subscription.Auth ?? "", payload, time.GetUtcNow());
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(encrypted.Body) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentEncoding.Add("aes128gcm");
                request.Headers.TryAddWithoutValidation("Authorization", encrypted.Authorization);
                request.Headers.Add("TTL", "86400");
                request.Headers.Add("Urgency", message.Kind == NotificationKind.InputRequested ? "high" : "normal");
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // The browser dropped the subscription.
                    db.PushSubscriptions.Remove(subscription);
                    results.Add(new ChannelResult(label, false, "The subscription has expired and was removed."));
                    continue;
                }
                subscription.LastUsedAt = time.GetUtcNow();
                results.Add(Result(label, response));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OtomoException or UriFormatException)
            {
                results.Add(Failed(label, ex));
            }
        }
        await db.SaveChangesAsync(ct);
        return results;
    }

    private async Task<ChannelResult> SendChannelAsync(StoredChannel channel, OutgoingNotification message, CancellationToken ct)
    {
        var client = http.CreateClient(HttpClientName);
        try
        {
            var url = channel.UrlSecretId is { } u ? await secrets.RevealAsync(u, "notification channel", ct) : null;
            var token = channel.TokenSecretId is { } t ? await secrets.RevealAsync(t, "notification channel", ct) : null;
            using var request = Build(channel, message, url, token);
            using var response = await client.SendAsync(request, ct);
            return Result(channel.Name, response);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OtomoException or UriFormatException)
        {
            return Failed(channel.Name, ex);
        }
    }

    private HttpRequestMessage Build(StoredChannel channel, OutgoingNotification m, string? url, string? token)
    {
        var text = string.IsNullOrEmpty(m.Body) ? m.Title : $"{m.Title}\n{m.Body}";
        switch (channel.Kind)
        {
            case NotificationChannelKind.Ntfy:
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(m.Body.Length > 0 ? m.Body : m.Title, Encoding.UTF8) };
                    // ntfy reads the title from a header; non-ASCII titles go RFC 2047 encoded.
                    request.Headers.TryAddWithoutValidation("Title", HeaderValue(m.Title));
                    request.Headers.TryAddWithoutValidation("Priority", m.Kind == NotificationKind.InputRequested ? "high" : "default");
                    if (m.Link is not null)
                    {
                        request.Headers.TryAddWithoutValidation("Click", m.Link);
                    }
                    Bearer(request, token);
                    return request;
                }
            case NotificationChannelKind.Gotify:
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, url!.TrimEnd('/') + "/message")
                    {
                        Content = JsonContent.Create(new { title = m.Title, message = m.Body, priority = m.Kind == NotificationKind.InputRequested ? 8 : 5 }),
                    };
                    request.Headers.TryAddWithoutValidation("X-Gotify-Key", token);
                    return request;
                }
            case NotificationChannelKind.Telegram:
                {
                    var api = options.Value.TelegramApiBaseUrl.TrimEnd('/');
                    return new HttpRequestMessage(HttpMethod.Post, $"{api}/bot{token}/sendMessage")
                    {
                        Content = JsonContent.Create(new { chat_id = channel.ChatId, text = m.Link is null ? text : $"{text}\n{m.Link}", disable_web_page_preview = true }),
                    };
                }
            default:
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = JsonContent.Create(new { id = m.Id, kind = m.Kind.ToString(), title = m.Title, body = m.Body, route = m.Route, url = m.Link, createdAt = m.CreatedAt }),
                    };
                    Bearer(request, token);
                    return request;
                }
        }
    }

    private static void Bearer(HttpRequestMessage request, string? token)
    {
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    private static string HeaderValue(string value) =>
        value.All(c => c is >= ' ' and <= '~') ? value : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=";

    private static ChannelResult Result(string label, HttpResponseMessage response) =>
        response.IsSuccessStatusCode ? new ChannelResult(label, true, null) : new ChannelResult(label, false, $"HTTP {(int)response.StatusCode}");

    private ChannelResult Failed(string label, Exception ex)
    {
        // The exception text may contain the URL (and a Telegram token in it): log and return the type only.
        log.LogWarning("Notification channel {Channel} failed: {Error}", label, ex.GetType().Name);
        return new ChannelResult(label, false, ex is TaskCanceledException ? "Timed out." : "The request failed.");
    }

    private static string Host(string endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host : "";
}
