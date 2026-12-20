using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Spec 28 CA-05: the CLI account endpoints with the fake sandbox and fake CLIs.</summary>
public sealed class CliAccountEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OtomoAppFactory Create() =>
        SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body, string? etag = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: OtomoJson.Options);
        }
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<CliAccountDto> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, text);
        return JsonSerializer.Deserialize<CliAccountDto>(text, OtomoJson.Options)!;
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(expected, text);
        using var problem = JsonDocument.Parse(text);
        return problem.RootElement.GetProperty("errorCode").GetString()!;
    }

    internal static Task<HttpResponseMessage> CreateAccountAsync(HttpClient client, string name, ExternalCliKind cli = ExternalCliKind.ClaudeCode,
        CliAccountAuth auth = CliAccountAuth.Subscription, string? apiKey = null, bool terms = true) =>
        client.PostAsJsonAsync("/api/cli-accounts", new { name, cli, auth, apiKey, acknowledgeTerms = terms }, OtomoJson.Options, Ct);

    [Fact]
    public async Task Accounts_are_created_edited_with_etags_and_switch_their_default()
    {
        await using var app = Create();
        var client = await app.AuthenticatedClientAsync();

        (await ErrorCodeAsync(await CreateAccountAsync(client, "No terms", terms: false), HttpStatusCode.BadRequest)).ShouldBe("terms_required");

        var first = await ReadAsync(await CreateAccountAsync(client, "Claude Max"), HttpStatusCode.Created);
        first.IsDefault.ShouldBeTrue();
        first.Status.ShouldBe(CliAccountStatus.NotSignedIn);
        first.TermsAcknowledgedAt.ShouldNotBeNull();
        var second = await ReadAsync(await CreateAccountAsync(client, "Claude Pro"), HttpStatusCode.Created);
        second.IsDefault.ShouldBeFalse();
        var codex = await ReadAsync(await CreateAccountAsync(client, "Codex Plus", ExternalCliKind.Codex), HttpStatusCode.Created);
        codex.IsDefault.ShouldBeTrue();
        (await ErrorCodeAsync(await CreateAccountAsync(client, "Claude Max"), HttpStatusCode.Conflict)).ShouldBe("name_taken");

        var get = await client.GetAsync($"/api/cli-accounts/{second.Id}", Ct);
        var etag = get.Headers.ETag!.Tag;
        (await SendAsync(client, HttpMethod.Put, $"/api/cli-accounts/{second.Id}", new { isDefault = true })).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var updated = await ReadAsync(await SendAsync(client, HttpMethod.Put, $"/api/cli-accounts/{second.Id}", new { isDefault = true, warnAtPercent = 75 }, etag), HttpStatusCode.OK);
        updated.IsDefault.ShouldBeTrue();
        updated.WarnAtPercent.ShouldBe(75);
        (await SendAsync(client, HttpMethod.Put, $"/api/cli-accounts/{second.Id}", new { name = "Stale" }, etag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        var list = await client.GetFromJsonAsync<List<CliAccountDto>>("/api/cli-accounts", OtomoJson.Options, Ct);
        list!.Where(a => a.IsDefault).Select(a => a.Name).Order().ShouldBe(["Claude Pro", "Codex Plus"]);

        var fresh = (await client.GetAsync($"/api/cli-accounts/{codex.Id}", Ct)).Headers.ETag!.Tag;
        (await ErrorCodeAsync(await SendAsync(client, HttpMethod.Put, $"/api/cli-accounts/{codex.Id}", new { cli = ExternalCliKind.ClaudeCode }, fresh), HttpStatusCode.Conflict))
            .ShouldBe("cli_account_immutable");
    }

    [Fact]
    public async Task Sign_in_runs_the_helper_in_the_account_terminal_and_checks_the_account()
    {
        await using var app = Create();
        var (client, token, _) = await app.DeviceClientAsync();
        var account = await ReadAsync(await CreateAccountAsync(client, "Claude Max"), HttpStatusCode.Created);

        var launchResponse = await client.PostAsync($"/api/cli-accounts/{account.Id}/sign-in", null, Ct);
        launchResponse.StatusCode.ShouldBe(HttpStatusCode.Accepted, await launchResponse.Content.ReadAsStringAsync(Ct));
        var launch = (await launchResponse.Content.ReadFromJsonAsync<TerminalLaunchDto>(OtomoJson.Options, Ct))!;
        launch.Command.ShouldBe("otomo-cli-account login claude-code");
        await using (var db = app.CreateDbContext())
        {
            (await db.CliAccounts.SingleAsync(a => a.Id == account.Id, Ct)).SandboxId.ShouldBe(launch.SandboxId);
        }

        // The account sandbox opens only through its launch.
        (await client.GetAsync($"/api/sandboxes/{launch.SandboxId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var ws = app.Server.CreateWebSocketClient();
        var uri = new Uri(app.Server.BaseAddress, $"ws/sandboxes/{launch.SandboxId}/terminal?session={launch.Session}&access_token={token}");
        using (var socket = await ws.ConnectAsync(uri, Ct))
        {
            await ExternalCliEndpointTests.ReceiveTextAsync(socket, "$ ");
            app.Provider().Session(launch.SandboxId).TerminalCommands.ShouldContain((launch.Session, (string?)launch.Command));
            await socket.SendAsync("exit\r"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
            await ExternalCliEndpointTests.ReceiveTextAsync(socket, "\"exit\"");
        }
        // Without a launch, the account sandbox's terminal is refused.
        await Should.ThrowAsync<Exception>(() => ws.ConnectAsync(uri, Ct));

        // After the terminal closes, the server checks the account (the fake helper signed it in).
        var signedIn = await WaitForAsync(client, account.Id, a => a.Status == CliAccountStatus.SignedIn);
        signedIn.CliVersion.ShouldBe("2.1.346 (Claude Code)");
        signedIn.SignedInAt.ShouldNotBeNull();

        var limits = await ReadAsync(await client.PostAsJsonAsync($"/api/cli-accounts/{account.Id}/check", new { limits = true }, OtomoJson.Options, Ct), HttpStatusCode.OK);
        limits.Limits!.Windows.Select(w => w.Key).ShouldBe(["five_hour", "seven_day"]);
        limits.Limits.Windows[0].UsedPercent.ShouldBe(21);
        var tooSoon = await client.PostAsJsonAsync($"/api/cli-accounts/{account.Id}/check", new { limits = true }, OtomoJson.Options, Ct);
        var text = await tooSoon.Content.ReadAsStringAsync(Ct);
        tooSoon.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, text);
        using (var problem = JsonDocument.Parse(text))
        {
            problem.RootElement.GetProperty("errorCode").GetString().ShouldBe("limits_check_too_soon");
            problem.RootElement.GetProperty("retryAfter").GetInt32().ShouldBeInRange(1, 60);
        }
        // A status check is not throttled.
        (await client.PostAsJsonAsync($"/api/cli-accounts/{account.Id}/check", new { limits = false }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var signedOut = await ReadAsync(await client.PostAsync($"/api/cli-accounts/{account.Id}/sign-out", null, Ct), HttpStatusCode.OK);
        signedOut.Status.ShouldBe(CliAccountStatus.NotSignedIn);
        app.Provider().Session(launch.SandboxId).Exists("/otomo/accounts/claude-code/oauth-token").ShouldBeFalse();
    }

    [Fact]
    public async Task An_account_an_agent_names_cannot_be_deleted_and_deletion_removes_its_sandbox()
    {
        await using var app = Create();
        var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var account = await ReadAsync(await CreateAccountAsync(client, "Codex Plus", ExternalCliKind.Codex), HttpStatusCode.Created);
        var spare = await ReadAsync(await CreateAccountAsync(client, "Codex Spare", ExternalCliKind.Codex, CliAccountAuth.ApiKey, "sk-codex-key-123456"), HttpStatusCode.Created);
        spare.Status.ShouldBe(CliAccountStatus.SignedIn);
        spare.ApiKeyHint.ShouldNotBeNull();
        await using (var db = app.CreateDbContext())
        {
            (await db.Secrets.AnyAsync(s => s.Name == "CLI_CODEX_SPARE_API_KEY", Ct)).ShouldBeTrue();
        }
        var config = ExternalCliEndpointTests.ExternalConfig(ExternalCliKind.Codex, ExternalCliAuth.Account) is var c
            ? c with { Harness = c.Harness with { ExternalCli = c.Harness.ExternalCli! with { AccountId = account.Id } } }
            : null;
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, config, "Coder");
        (await client.GetFromJsonAsync<CliAccountDto>($"/api/cli-accounts/{account.Id}", OtomoJson.Options, Ct))!.AgentCount.ShouldBe(1);

        var refused = await client.DeleteAsync($"/api/cli-accounts/{account.Id}", Ct);
        (await ErrorCodeAsync(refused, HttpStatusCode.Conflict)).ShouldBe("in_use");

        // A config with another CLI's account is refused.
        var claude = await ReadAsync(await CreateAccountAsync(client, "Claude Max"), HttpStatusCode.Created);
        var mismatch = await client.PostAsJsonAsync("/api/agents/validate-config", config! with
        {
            Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { AccountId = claude.Id } },
        }, OtomoJson.Options, Ct);
        (await mismatch.Content.ReadAsStringAsync(Ct)).ShouldContain("cli_account_mismatch");

        (await client.PostAsync($"/api/agents/{agentId}/archive", null, Ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/agents/{agentId}", Ct)).EnsureSuccessStatusCode();
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            sandboxId = (await db.CliAccounts.SingleAsync(a => a.Id == account.Id, Ct)).SandboxId!.Value;
        }
        (await client.DeleteAsync($"/api/cli-accounts/{account.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/cli-accounts/{spare.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using (var db = app.CreateDbContext())
        {
            (await db.CliAccounts.AnyAsync(a => a.Id == account.Id, Ct)).ShouldBeFalse();
            (await db.Sandboxes.AnyAsync(s => s.Id == sandboxId, Ct)).ShouldBeFalse();
            (await db.Secrets.AnyAsync(s => s.Name == "CLI_CODEX_SPARE_API_KEY", Ct)).ShouldBeFalse();
        }
        app.Provider().HasContainer(sandboxId).ShouldBeFalse();
    }

    private static async Task<CliAccountDto> WaitForAsync(HttpClient client, Guid id, Func<CliAccountDto, bool> condition)
    {
        CliAccountDto? last = null;
        for (var i = 0; i < 100; i++)
        {
            last = await client.GetFromJsonAsync<CliAccountDto>($"/api/cli-accounts/{id}", OtomoJson.Options, Ct);
            if (condition(last!))
            {
                return last!;
            }
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException($"The account did not reach the state; last: {JsonSerializer.Serialize(last, OtomoJson.Options)}");
    }
}
