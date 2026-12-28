using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>SS-06: an agent without a sandbox asks for a secret and uses it in a <c>web_fetch</c> header (spec 30 §6.5).</summary>
public sealed class SessionSecretFetchTests
{
    private const string Marker = "[secret:API_TOKEN]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A random value per test run, so it can only be found where the code put it.
    private static readonly string Value = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    /// <summary>An HTTP server on 127.0.0.1 that echoes the Authorization header, plainly and as base64, like a debug endpoint.</summary>
    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public EchoServer()
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var head = new StringBuilder();
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await stream.ReadAsync(buffer, _stop.Token);
                        if (n == 0)
                        {
                            break;
                        }
                        head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }
                    var auth = head.ToString().Split("\r\n").FirstOrDefault(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))?[14..].Trim() ?? "";
                    var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { authorization = auth, encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)) }));
                    var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                    await stream.WriteAsync(body, _stop.Token);
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopped.
            }
            _stop.Dispose();
        }
    }

    private static async Task<InputRequestDto> PendingAsync(HttpClient client, Guid threadId)
    {
        InputRequestDto? found = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={threadId}", OtomoJson.Options, Ct))!;
            found = page.Items.Count > 0 ? page.Items[0] : null;
            return found is not null;
        }, "a pending request");
        return found!;
    }

    [Fact]
    public async Task The_card_shows_the_placeholder_and_the_fetch_sends_the_value_only_to_the_allowed_host()
    {
        await using var server = new EchoServer();
        var url = $"http://127.0.0.1:{server.Port}/user";
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("request_secret", new { name = "API_TOKEN", reason = "To call the API as you.", allowedHosts = new[] { "127.0.0.1" } }),
            Turns.Tool("web_fetch", new { url, headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:API_TOKEN}}" } }),
            Turns.Tool("web_fetch", new { url = "https://example.com/", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:API_TOKEN}}" } }),
            Turns.Text("Done."));
        await using var app = Create(models, settings: new() { ["Otomo:Runtime:WebFetch:AllowPrivateNetworks"] = "true" });
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Who am I?")).RunId;

        // request_secret is read-only, so it asks for the secret without an approval.
        var secret = await PendingAsync(client, thread.Id);
        secret.Kind.ShouldBe(InputRequestKind.Secret);
        (await client.PostAsJsonAsync($"/api/input-requests/{secret.Id}/secret", new { value = Value }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The approval shows the placeholder, never the value; the approval key stays the host.
        var approval = await PendingAsync(client, thread.Id);
        approval.Kind.ShouldBe(InputRequestKind.Approval);
        approval.Payload.GetProperty("arguments").GetProperty("headers").GetProperty("Authorization").GetString().ShouldBe("Bearer {{secret:API_TOKEN}}");
        approval.Payload.GetProperty("approvalKey").GetString().ShouldBe("127.0.0.1");
        approval.Payload.GetRawText().ShouldNotContain(Value);
        (await client.PostAsJsonAsync($"/api/input-requests/{approval.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct))
            .IsSuccessStatusCode.ShouldBeTrue();

        // The second fetch goes to a host the secret isn't allowed for.
        var second = await PendingAsync(client, thread.Id);
        second.Id.ShouldNotBe(approval.Id);
        (await client.PostAsJsonAsync($"/api/input-requests/{second.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct))
            .IsSuccessStatusCode.ShouldBeTrue();
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        string Output(int i) => requests[i].Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        // The server got the value (it echoed it back); the model sees the marker, also for the base64 form.
        Output(2).ShouldContain($"\"authorization\":\"Bearer {Marker}\"");
        Output(2).ShouldNotContain(Value);
        Output(2).ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("Bearer " + Value))[..20]);
        Output(3).ShouldContain("Error (secret_host_not_allowed)");
        requests.ShouldAllBe(r => !r.Messages.Any(m => m.Text.Contains(Value, StringComparison.Ordinal)));
        JsonSerializer.Serialize(await EntriesAsync(client, thread.Id), OtomoJson.Options).ShouldNotContain(Value);
        SessionSecretServerTests.FilesContaining(app.DataDir, Value).ShouldBeEmpty();
    }
}
