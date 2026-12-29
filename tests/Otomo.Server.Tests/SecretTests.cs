using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Secrets;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 20 ST-07: the Secrets page's API. Metadata and where each secret is used; values go in and never come out;
/// a used secret cannot be deleted (409 <c>secret_in_use</c> with <c>usedBy</c>).
/// </summary>
public sealed class SecretTests
{
    private const string Value = "sk-settings-page-value-7f3a9c";
    private const string Rotated = "sk-rotated-value-0b1d2e3f";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body, string? etag)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: OtomoJson.Options);
        }
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue(etag));
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<SecretDto> ReadAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(status, text);
        text.ShouldNotContain(Value);
        text.ShouldNotContain(Rotated);
        return JsonSerializer.Deserialize<SecretDto>(text, OtomoJson.Options)!;
    }

    private static async Task<List<SecretDto>> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!;

    [Fact]
    public async Task Secrets_are_created_rotated_and_deleted_and_values_never_come_back()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var created = await SendAsync(client, HttpMethod.Post, "/api/secrets", new { name = "GitHub token", value = Value, kind = "Token", description = " For the repos " }, null);
        var secret = await ReadAsync(created, HttpStatusCode.Created);
        (secret.Name, secret.Kind, secret.Hint, secret.Description, secret.UsedBy.Count).ShouldBe(("GitHub token", SecretKind.Token, Value[^4..], "For the repos", 0));
        await (await SendAsync(client, HttpMethod.Post, "/api/secrets", new { name = "GitHub token", value = "x" }, null))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "name_taken");

        var url = $"/api/secrets/{secret.Id}";
        (await SendAsync(client, HttpMethod.Put, url, new { value = Rotated }, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        var etag = created.Headers.ETag!.Tag;
        var rotated = await SendAsync(client, HttpMethod.Put, url, new { value = Rotated }, etag);
        (await ReadAsync(rotated, HttpStatusCode.OK)).Hint.ShouldBe(Rotated[^4..]);
        await (await SendAsync(client, HttpMethod.Put, url, new { description = "stale" }, etag))
            .ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var described = await SendAsync(client, HttpMethod.Put, url, new { description = "Rotated" }, rotated.Headers.ETag!.Tag);
        (await ReadAsync(described, HttpStatusCode.OK)).Description.ShouldBe("Rotated");

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<Otomo.Core.Abstractions.ISecretStore>();
            (await store.RevealAsync(secret.Id, "test", Ct)).ShouldBe(Rotated);
        }
        var get = await client.GetAsync(url, Ct);
        await ReadAsync(get, HttpStatusCode.OK);
        (await client.GetStringAsync("/api/secrets", Ct)).ShouldNotContain(Rotated);

        (await SendAsync(client, HttpMethod.Delete, url, null, get.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "secret_not_found");
    }

    [Fact]
    public async Task Used_by_lists_every_owner_and_blocks_delete()
    {
        await using var app = Create(new ScriptedModels());
        var (client, _) = await SetUpAsync(app);
        var shared = await ReadAsync(
            await SendAsync(client, HttpMethod.Post, "/api/secrets", new { name = "Shared key", value = Value, kind = "ApiKey" }, null), HttpStatusCode.Created);

        // A sandbox template and an external CLI agent use the shared secret by ID.
        var template = await client.PostAsJsonAsync("/api/sandbox-templates", new
        {
            name = "Keyed",
            secretEnvVars = new Dictionary<string, object> { ["API_KEY"] = new { secretId = shared.Id } },
        }, OtomoJson.Options, Ct);
        template.StatusCode.ShouldBe(HttpStatusCode.Created, await template.Content.ReadAsStringAsync(Ct));
        var cli = await CreateAgentAsync(client, new AgentConfig
        {
            Harness = new HarnessConfig
            {
                Kind = HarnessKind.ExternalCli,
                ExternalCli = new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode, Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = shared.Id },
            },
            Sandbox = new SandboxSettings { Enabled = true },
        }, name: "Claude Code");

        // Provider connections, MCP servers and notification channels keep their own secrets.
        var provider = await client.PostAsJsonAsync("/api/providers",
            new { name = "Keyed provider", kind = "OpenAICompatible", baseUrl = "http://127.0.0.1:9/v1", apiKey = "sk-provider-key-123456" }, Ct);
        provider.StatusCode.ShouldBe(HttpStatusCode.Created, await provider.Content.ReadAsStringAsync(Ct));
        var mcp = await client.PostAsJsonAsync("/api/mcp-servers", new
        {
            name = "remote",
            transport = "Http",
            url = "http://127.0.0.1:9/mcp",
            secretHeaders = new Dictionary<string, object> { ["X-Api-Key"] = new { value = "key-abcdefghijkl" } },
        }, OtomoJson.Options, Ct);
        mcp.StatusCode.ShouldBe(HttpStatusCode.Created, await mcp.Content.ReadAsStringAsync(Ct));
        var current = await client.GetAsync("/api/notification-settings", Ct);
        var saved = await SendAsync(client, HttpMethod.Put, "/api/notification-settings", new
        {
            webPush = true,
            channels = new object[] { new { name = "Phone", kind = "Ntfy", url = "https://ntfy.example.com/topic", token = "tk_notification_token_1" } },
        }, current.Headers.ETag!.Tag);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));

        var secrets = await ListAsync(client);
        var usedBy = secrets.Single(s => s.Id == shared.Id).UsedBy;
        usedBy.Select(u => (u.Kind, u.Name)).OrderBy(u => u.Kind).ShouldBe([("agent", "Claude Code"), ("sandboxTemplate", "Keyed")]);
        usedBy.Single(u => u.Kind == "agent").Id.ShouldBe(cli);
        usedBy.Single(u => u.Kind == "agent").Section.ShouldBe("harness");
        secrets.SelectMany(s => s.UsedBy).Select(u => (u.Kind, u.Name)).ShouldContain(("mcpServer", "remote"));
        secrets.SelectMany(s => s.UsedBy).Where(u => u.Kind == "notificationChannel").Select(u => u.Name).Distinct().ShouldBe(["Phone"]);
        secrets.SelectMany(s => s.UsedBy).Select(u => (u.Kind, u.Name)).ShouldContain(("providerConnection", "Keyed provider"));

        var get = await client.GetAsync($"/api/secrets/{shared.Id}", Ct);
        var refused = await SendAsync(client, HttpMethod.Delete, $"/api/secrets/{shared.Id}", null, get.Headers.ETag!.Tag);
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, text);
        using var problem = JsonDocument.Parse(text);
        problem.RootElement.GetProperty("errorCode").GetString().ShouldBe("secret_in_use");
        problem.RootElement.GetProperty("usedBy").EnumerateArray()
            .Select(u => (u.GetProperty("kind").GetString(), u.GetProperty("name").GetString())).OrderBy(u => u.Item1)
            .ShouldBe([("agent", "Claude Code"), ("sandboxTemplate", "Keyed")]);
        (await ListAsync(client)).ShouldContain(s => s.Id == shared.Id);
    }

    [Fact]
    public async Task No_get_endpoint_returns_a_secret_value()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("done"));
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var secret = await ReadAsync(
            await SendAsync(client, HttpMethod.Post, "/api/secrets", new { name = "Sweep", value = Value }, null), HttpStatusCode.Created);
        // A finished run, for its trace (spec 18 OB-04).
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "hello")).RunId;
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        // An external CLI agent with the secret as its API key (spec 08 §6.1): the key goes into the CLI process's
        // environment only. The CLI prints it (a tool ran `env`, and on stderr); it reaches no entry, row or trace.
        var external = await CreateAgentAsync(client, ExternalCliEndpointTests.ExternalConfig(auth: ExternalCliAuth.ApiKey) is var c
            ? c with { Harness = c.Harness with { ExternalCli = c.Harness.ExternalCli! with { ApiKeySecretId = secret.Id } } }
            : null, "Cli");
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            var row = await db.Agents.FindAsync([external], Ct);
            row!.ExternalCliTermsAcknowledgedAt = DateTimeOffset.UtcNow;
            sandboxId = row.SandboxId!.Value;
            await db.SaveChangesAsync(Ct);
        }
        await app.Manager().GetSessionAsync(external, Ct);
        var session = app.Provider().Session(sandboxId);
        session.OnExec("command -v claude", "2.1.346 (Claude Code)\n");
        var externalThread = await CreateThreadAsync(client, external);
        var externalRun = (await SubmitAsync(client, externalThread.Id, "print the environment")).RunId;
        await WaitUntilAsync(() => Task.FromResult(session.ProcessCalls.Any(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true)), "the CLI to start");
        var process = session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        process.Env!["ANTHROPIC_API_KEY"].ShouldBe(Value);
        process.Command.ShouldNotContain(Value);
        var processId = (await session.ListProcessesAsync(Ct)).Single(p => p.Name == process.Name).ProcessId;
        session.AppendProcessOutput(processId, string.Join('\n',
            """{"type":"system","subtype":"init","session_id":"s1","model":"claude-sonnet-4-6"}""",
            """{"type":"assistant","message":{"id":"m1","role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"env"}}]}}""",
            $$$"""{"type":"user","message":{"role":"user","content":[{"tool_use_id":"t1","type":"tool_result","content":"ANTHROPIC_API_KEY={{{Value}}}\nHOME=/home/agent"}]}}""",
            $$$"""{"type":"assistant","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"Your key is {{{Value}}}."}]}}""",
            $$$"""{"type":"mystery","key":"{{{Value}}}"}""",
            "") + "\n");
        session.AppendProcessOutput(processId, "", $"fatal: auth failed for {Value}\n");
        session.CompleteProcess(processId, 1);
        await WaitForRunAsync(client, externalRun, RunStatus.Failed);
        var externalEntries = await client.GetStringAsync($"/api/threads/{externalThread.Id}/entries", Ct);
        externalEntries.ShouldContain("[redacted]");
        externalEntries.ShouldContain("auth failed for [redacted]");

        // A CLI account with an API key (spec 28): the key becomes a secret of its own, returned only as a hint.
        var account = await client.PostAsJsonAsync("/api/cli-accounts",
            new { name = "Keyed account", cli = "Codex", auth = "ApiKey", apiKey = Value, acknowledgeTerms = true }, Ct);
        account.StatusCode.ShouldBe(HttpStatusCode.Created, await account.Content.ReadAsStringAsync(Ct));
        using var accountJson = JsonDocument.Parse(await account.Content.ReadAsStringAsync(Ct));
        var accountId = accountJson.RootElement.GetProperty("id").GetGuid();

        // Every GET without path parameters, and the secret's own page; streams are cut off after a moment.
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json", Ct));
        var paths = doc.RootElement.GetProperty("paths").EnumerateObject()
            .Where(p => p.Value.TryGetProperty("get", out _) && !p.Name.Contains('{', StringComparison.Ordinal))
            .Select(p => p.Name)
            .Append($"/api/secrets/{secret.Id}")
            .Append($"/api/runs/{runId}/trace")
            .Append($"/api/runs/{externalRun}/trace")
            .Append($"/api/runs/{externalRun}")
            .Append($"/api/threads/{externalThread.Id}/entries")
            .Append($"/api/agents/{external}")
            .Append($"/api/agents/{external}/external-cli")
            .Append($"/api/cli-accounts/{accountId}")
            .ToList();
        paths.Count.ShouldBeGreaterThan(20);
        foreach (var path in paths)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                body.ShouldNotContain(Value, customMessage: path);
            }
            catch (Exception e) when (timeout.IsCancellationRequested && !Ct.IsCancellationRequested
                && e is OperationCanceledException or HttpRequestException or IOException)
            {
                // A stream (events, logs) that stays open; it carries no stored values. Cut off while its body is read,
                // the test host reports "the client aborted the request" instead of a cancellation.
            }
        }

        // No row of the database holds the value in plain text: run state, entries, tool calls, traces, outbox.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(app.DataDir, "*.db*", SearchOption.AllDirectories))
        {
            byte[] bytes;
            await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, Ct);
                bytes = buffer.ToArray();
            }
            bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Value)).ShouldBe(-1, file);
        }
    }
}
