using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Server.Endpoints;
using Otomo.Server.Notifications;
using Otomo.TestKit;
using Serilog.Core;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>HL-07: notification settings, webhook channels, Web Push, presence and redaction.</summary>
public sealed class NotificationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string NtfyToken = "tk_ntfy_secret_value_123";
    private const string GotifyToken = "gotify-app-token-456";
    private const string TelegramToken = "123456:telegram-bot-token-789";
    private const string WebhookToken = "webhook-bearer-000";

    private static async Task<OtomoAppFactory> AppAsync(MockHttpServer mock, ScriptedModels models, CollectingSink? sink = null)
    {
        var app = Create(models, settings: new Dictionary<string, string?>
        {
            ["Otomo:Notifications:TelegramApiBaseUrl"] = mock.Url("/telegram"),
            ["Otomo:PublicBaseUrl"] = "https://otomo.example.com",
        });
        if (sink is not null)
        {
            var extra = app.ExtraServices;
            app.ExtraServices = services =>
            {
                extra?.Invoke(services);
                services.AddSingleton<ILogEventSink>(sink);
            };
        }
        await Task.CompletedTask;
        return app;
    }

    private static async Task<HttpResponseMessage> SaveSettingsAsync(HttpClient client, object settings)
    {
        var current = await client.GetAsync("/api/notification-settings", Ct);
        current.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/notification-settings") { Content = JsonContent.Create(settings, options: OtomoJson.Options) };
        request.Headers.IfMatch.Add(current.Headers.ETag!);
        return await client.SendAsync(request, Ct);
    }

    private static object AllChannels(MockHttpServer mock) => new
    {
        webPush = true,
        channels = new object[]
        {
            new { name = "Phone (ntfy)", kind = "Ntfy", url = mock.Url("/ntfy/otomo-topic"), token = NtfyToken },
            new { name = "Gotify", kind = "Gotify", url = mock.Url("/gotify"), token = GotifyToken },
            new { name = "Telegram", kind = "Telegram", token = TelegramToken, chatId = "4242" },
            new { name = "Hook", kind = "Webhook", url = mock.Url("/hook"), token = WebhookToken },
        },
    };

    private static async Task<Guid> AskAsync(HttpClient client, Guid agentId, ScriptedModels models)
    {
        models.Script(Turns.Tool("ask_user", new { question = "Which region?" }), Turns.Text("ok"));
        var thread = await CreateThreadAsync(client, agentId);
        await SubmitAsync(client, thread.Id, "analyze");
        return thread.Id;
    }

    [Fact]
    public async Task Settings_hide_urls_and_tokens_and_need_if_match()
    {
        await using var mock = await MockHttpServer.StartAsync(Ct);
        var sink = new CollectingSink();
        await using var app = await AppAsync(mock, new ScriptedModels(), sink);
        var client = await app.AuthenticatedClientAsync();

        var defaults = await client.GetFromJsonAsync<NotificationSettingsDto>("/api/notification-settings", OtomoJson.Options, Ct);
        defaults!.Events.Values.ShouldAllBe(on => on);
        defaults.Channels.ShouldBeEmpty();

        using (var noIfMatch = new HttpRequestMessage(HttpMethod.Put, "/api/notification-settings") { Content = JsonContent.Create(new { webPush = true }) })
        {
            (await client.SendAsync(noIfMatch, Ct)).StatusCode.ShouldBe((HttpStatusCode)428);
        }
        var saved = await SaveSettingsAsync(client, AllChannels(mock));
        var raw = await saved.Content.ReadAsStringAsync(Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, raw);
        foreach (var secret in new[] { NtfyToken, GotifyToken, TelegramToken, WebhookToken, "otomo-topic" })
        {
            raw.ShouldNotContain(secret);
        }
        var dto = JsonSerializer.Deserialize<NotificationSettingsDto>(raw, OtomoJson.Options)!;
        dto.Channels.Count.ShouldBe(4);
        dto.Channels[0].HasToken.ShouldBeTrue();
        dto.Channels[0].UrlHint.ShouldBe(mock.BaseUrl.GetLeftPart(UriPartial.Authority));
        dto.Channels[2].HasUrl.ShouldBeFalse();
        dto.Channels[2].ChatId.ShouldBe("4242");
        (await client.GetStringAsync("/api/notification-settings", Ct)).ShouldNotContain(NtfyToken);

        // Saving again without URL or token keeps them; removing a channel deletes its secrets.
        await using (var db = app.CreateDbContext())
        {
            (await db.Secrets.CountAsync(s => s.Name.StartsWith("notifications/"), Ct)).ShouldBe(7);
        }
        var keep = await SaveSettingsAsync(client, new
        {
            webPush = false,
            events = new Dictionary<string, bool> { ["RunCompleted"] = false },
            channels = new[] { new { id = dto.Channels[0].Id, name = "Phone", kind = "Ntfy" } },
        });
        keep.StatusCode.ShouldBe(HttpStatusCode.OK, await keep.Content.ReadAsStringAsync(Ct));
        var kept = (await keep.Content.ReadFromJsonAsync<NotificationSettingsDto>(OtomoJson.Options, Ct))!;
        kept.Channels.Single().HasToken.ShouldBeTrue();
        kept.Events[NotificationKind.RunCompleted].ShouldBeFalse();
        await using (var db = app.CreateDbContext())
        {
            (await db.Secrets.CountAsync(s => s.Name.StartsWith("notifications/"), Ct)).ShouldBe(2);
        }

        var invalid = await SaveSettingsAsync(client, new { webPush = true, channels = new[] { new { name = "Bot", kind = "Telegram" } } });
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var logs = string.Join("\n", sink.Events.Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)));
        foreach (var secret in new[] { NtfyToken, GotifyToken, TelegramToken, WebhookToken })
        {
            logs.ShouldNotContain(secret);
        }
    }

    [Fact]
    public async Task A_question_notifies_every_channel_without_leaking_tokens_into_logs()
    {
        await using var mock = await MockHttpServer.StartAsync(Ct);
        var sink = new CollectingSink();
        var models = new ScriptedModels();
        await using var app = await AppAsync(mock, models, sink);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        (await SaveSettingsAsync(client, AllChannels(mock))).EnsureSuccessStatusCode();
        mock.StatusFor["/gotify/message"] = 500;

        var thread = await AskAsync(client, agentId, models);

        await WaitUntilAsync(() => Task.FromResult(mock.Requests.Count >= 4), "the channel calls");
        var requests = mock.Requests.ToList();
        var ntfy = requests.Single(r => r.Path == "/ntfy/otomo-topic");
        ntfy.Header("Title").ShouldBe("Helper asks a question");
        ntfy.Header("Authorization").ShouldBe("Bearer " + NtfyToken);
        ntfy.Header("Click").ShouldBe($"https://otomo.example.com/agents/{agentId}/threads/{thread}");
        ntfy.Text.ShouldBe("Which region?");
        requests.Single(r => r.Path == "/gotify/message").Header("X-Gotify-Key").ShouldBe(GotifyToken);
        var telegram = requests.Single(r => r.Path == $"/telegram/bot{TelegramToken}/sendMessage");
        var message = JsonDocument.Parse(telegram.Body).RootElement;
        message.GetProperty("chat_id").GetString().ShouldBe("4242");
        message.GetProperty("text").GetString()!.ShouldStartWith("Helper asks a question\nWhich region?");
        var hook = requests.Single(r => r.Path == "/hook");
        hook.Header("Authorization").ShouldBe("Bearer " + WebhookToken);
        JsonDocument.Parse(hook.Body).RootElement.GetProperty("kind").GetString().ShouldBe("InputRequested");

        await using (var db = app.CreateDbContext())
        {
            (await db.Notifications.AsNoTracking().SingleAsync(Ct)).DispatchedAt.ShouldNotBeNull();
        }
        var logs = string.Join("\n", sink.Events.Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)));
        foreach (var secret in new[] { NtfyToken, GotifyToken, TelegramToken, WebhookToken })
        {
            logs.ShouldNotContain(secret);
        }
    }

    [Fact]
    public async Task Presence_on_the_thread_and_turned_off_events_suppress_external_sends()
    {
        await using var mock = await MockHttpServer.StartAsync(Ct);
        var models = new ScriptedModels();
        await using var app = await AppAsync(mock, models);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        (await SaveSettingsAsync(client, new { webPush = false, channels = new[] { new { name = "Hook", kind = "Webhook", url = mock.Url("/hook") } } })).EnsureSuccessStatusCode();
        var (device, token, _) = await app.DeviceClientAsync(setUp: false);
        device.Dispose();

        // The user is looking at the thread: no external send.
        var thread = await CreateThreadAsync(client, agentId);
        await using (var hub = RealtimeTests.Connect(app, token))
        {
            await hub.StartAsync(Ct);
            await hub.InvokeAsync("SetPresence", thread.Id, Ct);
            // Only the question: the run keeps waiting, so a later scripted turn belongs to the next run.
            models.Script(Turns.Tool("ask_user", new { question = "Here?" }));
            await SubmitAsync(client, thread.Id, "go");
            await WaitUntilAsync(async () =>
            {
                await using var db = app.CreateDbContext();
                return await db.Notifications.AnyAsync(n => n.DispatchedAt != null, Ct);
            }, "the notification to be handled");
            mock.Requests.ShouldBeEmpty();
        }

        // Elsewhere, but the event kind is off: still nothing.
        (await SaveSettingsAsync(client, new
        {
            webPush = false,
            events = new Dictionary<string, bool> { ["InputRequested"] = false },
            channels = (await client.GetFromJsonAsync<NotificationSettingsDto>("/api/notification-settings", OtomoJson.Options, Ct))!.Channels
                .Select(c => new { id = c.Id, name = c.Name, kind = c.Kind.ToString() }),
        })).EnsureSuccessStatusCode();
        await AskAsync(client, agentId, models);
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            return await db.Notifications.CountAsync(n => n.DispatchedAt != null, Ct) == 2;
        }, "the second notification to be handled");
        mock.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Web_push_sends_an_encrypted_message_and_drops_expired_subscriptions()
    {
        await using var mock = await MockHttpServer.StartAsync(Ct);
        var models = new ScriptedModels();
        await using var app = await AppAsync(mock, models);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var vapid = (await client.GetFromJsonAsync<VapidPublicKeyDto>("/api/push/vapid-public-key", OtomoJson.Options, Ct))!.PublicKey;
        Base64Url.DecodeFromChars(vapid).Length.ShouldBe(65);

        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var browserPublic = WebPushCrypto.Uncompressed(browser.ExportParameters(false).Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);
        var keys = new { p256dh = Base64Url.EncodeToString(browserPublic), auth = Base64Url.EncodeToString(authSecret) };
        var live = await client.PostAsJsonAsync("/api/push-subscriptions", new { endpoint = mock.Url("/push/live"), keys }, OtomoJson.Options, Ct);
        live.StatusCode.ShouldBe(HttpStatusCode.Created, await live.Content.ReadAsStringAsync(Ct));
        (await client.PostAsJsonAsync("/api/push-subscriptions", new { endpoint = mock.Url("/push/gone"), keys }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/push-subscriptions", new { endpoint = "http://example.com/push", keys }, OtomoJson.Options, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        mock.StatusFor["/push/gone"] = 410;

        await AskAsync(client, agentId, models);

        await WaitUntilAsync(() => Task.FromResult(mock.Requests.Count >= 2), "the push requests");
        var push = mock.Requests.Single(r => r.Path == "/push/live");
        push.Header("Content-Encoding").ShouldBe("aes128gcm");
        push.Header("Urgency").ShouldBe("high");
        var authorization = push.Header("Authorization")!;
        authorization.ShouldStartWith("vapid t=");
        authorization.ShouldEndWith(", k=" + vapid);
        VerifyJwt(authorization["vapid t=".Length..authorization.IndexOf(',', StringComparison.Ordinal)], vapid, mock.BaseUrl.GetLeftPart(UriPartial.Authority));

        var payload = JsonDocument.Parse(Decrypt(push.Body, browser, browserPublic, authSecret)).RootElement;
        payload.GetProperty("title").GetString().ShouldBe("Helper asks a question");
        payload.GetProperty("url").GetString()!.ShouldStartWith($"/agents/{agentId}/threads/");

        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            return await db.PushSubscriptions.CountAsync(Ct) == 1;
        }, "the expired subscription to be removed");
    }

    [Fact]
    public async Task The_test_endpoint_reports_each_channel()
    {
        await using var mock = await MockHttpServer.StartAsync(Ct);
        await using var app = await AppAsync(mock, new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        (await SaveSettingsAsync(client, new
        {
            webPush = true,
            channels = new object[]
            {
                new { name = "Good", kind = "Webhook", url = mock.Url("/good") },
                new { name = "Bad", kind = "Webhook", url = mock.Url("/bad") },
            },
        })).EnsureSuccessStatusCode();
        mock.StatusFor["/bad"] = 403;

        var result = (await (await client.PostAsync("/api/notification-settings/test", null, Ct)).Content.ReadFromJsonAsync<NotificationTestDto>(OtomoJson.Options, Ct))!;

        result.Results.Select(r => (r.Channel, r.Ok)).ShouldBe([("Good", true), ("Bad", false)]);
        result.Results[1].Error.ShouldBe("HTTP 403");
    }

    [Fact]
    public void Web_push_encryption_round_trips_with_the_browser_keys()
    {
        var vapid = WebPushCrypto.GenerateKeys();
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var browserPublic = WebPushCrypto.Uncompressed(browser.ExportParameters(false).Q);
        var auth = RandomNumberGenerator.GetBytes(16);
        var now = DateTimeOffset.Parse("2026-12-13T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        var message = WebPushCrypto.Encrypt(vapid, "mailto:ops@example.com", new Uri("https://push.example.net/send/abc"),
            Base64Url.EncodeToString(browserPublic), Base64Url.EncodeToString(auth), Encoding.UTF8.GetBytes("hello push"), now);

        Encoding.UTF8.GetString(Decrypt(message.Body, browser, browserPublic, auth)).ShouldBe("hello push");
        BinaryPrimitives.ReadUInt32BigEndian(message.Body.AsSpan(16)).ShouldBe((uint)WebPushCrypto.RecordSize);
        var token = message.Authorization["vapid t=".Length..message.Authorization.IndexOf(',', StringComparison.Ordinal)];
        var claims = VerifyJwt(token, vapid.PublicKey, "https://push.example.net");
        claims.GetProperty("sub").GetString().ShouldBe("mailto:ops@example.com");
        claims.GetProperty("exp").GetInt64().ShouldBe(now.AddHours(12).ToUnixTimeSeconds());
    }

    /// <summary>The browser's side of RFC 8291: decrypts with the subscription's private key.</summary>
    private static byte[] Decrypt(byte[] body, ECDiffieHellman browser, byte[] browserPublic, byte[] auth)
    {
        var salt = body[..16];
        int idLength = body[20];
        var serverPublic = body[21..(21 + idLength)];
        var cipher = body[(21 + idLength)..^16];
        var tag = body[^16..];
        using var server = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = WebPushCrypto.Point(serverPublic) });
        var secret = browser.DeriveRawSecretAgreement(server.PublicKey);
        var (cek, nonce) = WebPushCrypto.DeriveKeys(secret, auth, browserPublic, serverPublic, salt);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(cek, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        plain[^1].ShouldBe((byte)0x02);
        return plain[..^1];
    }

    private static JsonElement VerifyJwt(string jwt, string publicKey, string audience)
    {
        var parts = jwt.Split('.');
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = WebPushCrypto.Point(Base64Url.DecodeFromChars(publicKey)) });
        key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation).ShouldBeTrue();
        var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
        claims.GetProperty("aud").GetString().ShouldBe(audience);
        return claims;
    }
}
