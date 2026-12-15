using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.Tests;

/// <summary>A <see cref="ServerProfileStore"/> over in-memory preferences and secure storage, pairing with <see cref="FakePairingServer"/> through a real <see cref="ServerPairingClient"/>.</summary>
internal sealed class ProfileFakes : IDisposable
{
    public ProfileFakes(bool desktop = true)
    {
        Local = desktop ? new FakeLocalServer(Connection) : null;
        Pairing = new ServerPairingClient(new HttpClient(Server), Platform, PairingLog);
        Store = Create();
    }

    public FakePreferences Preferences { get; } = new();
    public FakeSecureStore Tokens { get; } = new();
    public FakePairingServer Server { get; } = new();
    public ActiveConnection Connection { get; } = new();
    public BridgeFakes.TestPlatform Platform { get; } = new();
    public ManualTime Time { get; } = new();
    public ListLogger<ServerProfileStore> Log { get; } = new();
    public ListLogger<ServerPairingClient> PairingLog { get; } = new();
    public FakeLocalServer? Local { get; }
    public ServerPairingClient Pairing { get; }
    public ServerProfileStore Store { get; private set; }
    public List<ActiveProfileChangedEventArgs> Changes { get; } = [];

    /// <summary>The next app run: a new store on the same preferences and secure storage, with no active connection.</summary>
    public ServerProfileStore NextAppRun()
    {
        Store.Dispose();
        Connection.Clear();
        Store = Create();
        return Store;
    }

    /// <summary>Every line the store and the pairing client logged.</summary>
    public IEnumerable<string> LogLines => Log.Lines.Concat(PairingLog.Lines);

    public void Dispose()
    {
        Store.Dispose();
        Server.Dispose();
    }

    private ServerProfileStore Create()
    {
        var store = new ServerProfileStore(Preferences, Tokens, Pairing, Connection, Platform, Time, Log, Local);
        store.ActiveProfileChanged += (_, e) => Changes.Add(e);
        return store;
    }
}

internal sealed class FakePreferences : ILocalPreferences
{
    public ConcurrentDictionary<string, string> Values { get; } = new();

    public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Values.TryGetValue(key, out var v) ? v : null);

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        Values[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        Values.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}

internal sealed class FakeSecureStore : ISecureTokenStore
{
    public ConcurrentDictionary<string, string> Values { get; } = new();

    /// <summary>No Secret Service: every call fails.</summary>
    public bool Unavailable { get; set; }

    /// <summary>Reads work, writes fail (a store that breaks between the probe and the write).</summary>
    public bool WritesFail { get; set; }

    public Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ThrowIfUnavailable();
        return Task.FromResult(Values.TryGetValue(key, out var v) ? v : null);
    }

    public Task SetAsync(string key, string value, CancellationToken ct)
    {
        ThrowIfUnavailable();
        if (WritesFail)
        {
            throw new SecureStorageUnavailableException("The Secret Service failed: the collection is locked");
        }
        Values[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ThrowIfUnavailable();
        Values.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    private void ThrowIfUnavailable()
    {
        if (Unavailable)
        {
            throw new SecureStorageUnavailableException("The Secret Service failed: org.freedesktop.secrets was not provided");
        }
    }
}

internal sealed class FakeLocalServer(ActiveConnection connection) : ILocalServerControl
{
    public Uri? BaseUrl { get; set; } = new("http://127.0.0.1:5391/");
    public int Releases { get; private set; }

    public Task ReleaseAsync(CancellationToken ct)
    {
        Releases++;
        connection.ClearIfProfile(ServerProfileStore.LocalProfileId);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Answers like otomo's <c>POST /api/devices/pair</c> and <c>DELETE /api/devices/{id}</c> (spec 03 §5.6): open codes are
/// single-use; each pairing creates a device with a new <c>otd_</c> token; a device may revoke itself with its token.
/// </summary>
internal sealed class FakePairingServer : HttpMessageHandler
{
    public HashSet<string> Codes { get; } = new(StringComparer.Ordinal) { "K7QP-M3XD", "ABCD-2345" };
    public ConcurrentDictionary<Guid, (string Token, bool Revoked)> Devices { get; } = new();
    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>Overrides the answer to a pairing request.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage>? RespondToPair { get; set; }

    /// <summary>Makes every request fail as if the server were not reachable.</summary>
    public bool Unreachable { get; set; }

    public sealed record Request(HttpMethod Method, Uri Url, string? Authorization, string? Client, string? Body);

    public string TokenOf(Guid device) => Devices[device].Token;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new Request(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Otomo-Client", out var client) ? client.Single() : null, body));
        if (Unreachable)
        {
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (otomo.example:443)");
        }
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path.EndsWith("/api/devices/pair", StringComparison.Ordinal))
        {
            if (RespondToPair is not null)
            {
                return RespondToPair(request);
            }
            using var json = JsonDocument.Parse(body!);
            var code = json.RootElement.GetProperty("code").GetString()!;
            if (!Codes.Remove(code))
            {
                return Problem(HttpStatusCode.BadRequest, "invalid_code");
            }
            var id = Guid.CreateVersion7();
            var token = "otd_" + Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray())
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Devices[id] = (token, false);
            return Json(HttpStatusCode.OK, $$"""{"deviceId":"{{id}}","token":"{{token}}"}""");
        }
        if (request.Method == HttpMethod.Delete && path.Contains("/api/devices/", StringComparison.Ordinal))
        {
            var id = Guid.Parse(path[(path.LastIndexOf('/') + 1)..]);
            var bearer = request.Headers.Authorization?.Parameter;
            if (bearer is null || !Devices.Values.Any(d => d.Token == bearer && !d.Revoked))
            {
                return Problem(HttpStatusCode.Unauthorized, "unauthenticated");
            }
            if (!Devices.TryGetValue(id, out var device))
            {
                return Problem(HttpStatusCode.NotFound, "device_not_found");
            }
            Devices[id] = device with { Revoked = true };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        return Problem(HttpStatusCode.NotFound, "not_found");
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Problem(HttpStatusCode status, string errorCode) =>
        new(status) { Content = new StringContent($$"""{"title":"Refused: secret detail","status":{{(int)status}},"errorCode":"{{errorCode}}"}""", Encoding.UTF8, "application/problem+json") };
}
