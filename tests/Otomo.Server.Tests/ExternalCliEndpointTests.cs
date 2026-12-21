using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>EH-02, EH-03: status, install and sign-in endpoints of external CLI agents, with the fake sandbox.</summary>
public sealed class ExternalCliEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AgentConfig ExternalConfig(ExternalCliKind cli = ExternalCliKind.ClaudeCode, ExternalCliAuth auth = ExternalCliAuth.Subscription) =>
        SandboxTestApp.SandboxConfig() with
        {
            Harness = new HarnessConfig
            {
                Kind = HarnessKind.ExternalCli,
                ExternalCli = new ExternalCliConfig { Cli = cli, Auth = auth, PermissionMode = ExternalPermissionMode.AcceptEdits },
            },
        };

    private static async Task<(OtomoAppFactory App, HttpClient Client, string Token, Guid AgentId, Guid SandboxId)> SetUpAsync()
    {
        var app = SandboxTestApp.Create();
        var (_, token, _) = await app.DeviceClientAsync();
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await RuntimeTestApp.AddConnectionAsync(app);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, ExternalConfig(), "Claude");
        await using var db = app.CreateDbContext();
        var agent = await db.Agents.FindAsync([agentId], Ct);
        return (app, client, token, agentId, agent!.SandboxId!.Value);
    }

    [Fact]
    public async Task Status_is_unchecked_until_a_check_and_install_runs_npm_in_the_sandbox()
    {
        var (app, client, _, agentId, sandboxId) = await SetUpAsync();
        await using var _ = app;
        using var __ = client;

        var unchecked_ = await client.GetFromJsonAsync<ExternalCliStatusDto>($"/api/agents/{agentId}/external-cli", OtomoJson.Options, Ct);
        unchecked_!.Checked.ShouldBeFalse();
        unchecked_.Cli.ShouldBe(ExternalCliKind.ClaudeCode);
        unchecked_.LoginCommand.ShouldBe("claude auth login");
        unchecked_.InstallCommand.ShouldContain("@anthropic-ai/claude-code@latest");

        await app.Manager().GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        session.OnExec(r => r.Command.Contains("command -v claude", StringComparison.Ordinal) ? new Otomo.Sandbox.Contracts.ExecResult(127, "", "", 1, false, false) : null);
        var check = await client.PostAsync($"/api/agents/{agentId}/external-cli/check", null, Ct);
        check.StatusCode.ShouldBe(HttpStatusCode.OK, await check.Content.ReadAsStringAsync(Ct));
        var missing = await check.Content.ReadFromJsonAsync<ExternalCliStatusDto>(OtomoJson.Options, Ct);
        missing!.Checked.ShouldBeTrue();
        missing.Installed.ShouldBeFalse();
        missing.Ready.ShouldBeFalse();

        var install = await client.PostAsync($"/api/agents/{agentId}/external-cli/install", null, Ct);
        install.StatusCode.ShouldBe(HttpStatusCode.Accepted, await install.Content.ReadAsStringAsync(Ct));
        var started = await install.Content.ReadFromJsonAsync<CliProcessStartedDto>(OtomoJson.Options, Ct);
        session.ProcessCalls.ShouldHaveSingleItem().Command.ShouldContain("npm install -g");
        var output = await client.GetFromJsonAsync<CliProcessOutputDto>($"/api/agents/{agentId}/external-cli/install/{started!.ProcessId}?offset=0", OtomoJson.Options, Ct);
        output!.ProcessId.ShouldBe(started.ProcessId);
    }

    [Fact]
    public async Task Sign_in_opens_a_terminal_running_the_login_command_and_checks_again_when_it_closes()
    {
        var (app, client, token, agentId, sandboxId) = await SetUpAsync();
        await using var _ = app;
        using var __ = client;
        await app.Manager().GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        session.OnExec("command -v claude", "2.1.346 (Claude Code)\n");

        var response = await client.PostAsync($"/api/agents/{agentId}/external-cli/sign-in", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var launch = (await response.Content.ReadFromJsonAsync<TerminalLaunchDto>(OtomoJson.Options, Ct))!;
        launch.SandboxId.ShouldBe(sandboxId);
        launch.Session.ShouldBe(ExternalCliEndpoints.SignInSession);
        launch.Command.ShouldBe("claude auth login");

        var ws = app.Server.CreateWebSocketClient();
        var uri = new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal?session={launch.Session}&access_token={token}");
        using (var socket = await ws.ConnectAsync(uri, Ct))
        {
            await ReceiveTextAsync(socket, "$ ");
            session.TerminalCommands.ShouldContain(("cli-login", (string?)"claude auth login"));
            // The user signs in inside the terminal; the CLI writes its credential file, then the terminal ends.
            session.AddFile("/home/agent/.claude/.credentials.json", "{\"token\":\"subscription-secret\"}", "0600");
            await socket.SendAsync("exit\r"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
            await ReceiveTextAsync(socket, "\"exit\"");
        }

        ExternalCliStatusDto? status = null;
        await RuntimeTestApp.WaitUntilAsync(async () =>
        {
            status = await client.GetFromJsonAsync<ExternalCliStatusDto>($"/api/agents/{agentId}/external-cli", OtomoJson.Options, Ct);
            return status!.Checked && status.SignedIn;
        }, "the CLI to be checked again after the sign-in terminal closed");
        status!.Ready.ShouldBeTrue();
        status.Version.ShouldBe("2.1.346");
        session.FileReads.ShouldNotContain(p => p.Contains(".claude", StringComparison.Ordinal), string.Join(", ", session.FileReads));

        // The launch is used once: opening the session again only attaches, it starts no second login.
        using (var again = await ws.ConnectAsync(uri, Ct))
        {
            await ReceiveTextAsync(again, "$ ");
        }
        session.TerminalCommands.Count(c => c.Command is not null).ShouldBe(1);
    }

    [Fact]
    public async Task Terms_are_acknowledged_once_and_runs_wait_for_it()
    {
        var (app, client, _, agentId, _) = await SetUpAsync();
        await using var _ = app;
        using var __ = client;
        var before = await client.GetFromJsonAsync<ExternalCliStatusDto>($"/api/agents/{agentId}/external-cli", OtomoJson.Options, Ct);
        before!.TermsAcknowledgedAt.ShouldBeNull();

        // Without the acknowledgment a run fails at once with an action for the UI.
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var runId = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "hi")).RunId;
        var failed = await RuntimeTestApp.WaitForRunAsync(client, runId, RunStatus.Failed);
        failed.ErrorCode.ShouldBe("external_cli_terms_required");
        var error = (await RuntimeTestApp.EntriesAsync(client, thread.Id)).Items.Single(e => e.Type == Core.Entries.EntryTypes.Error);
        error.Payload.GetProperty("action").GetString().ShouldBe("acknowledgeTerms");

        var first = await client.PostAsync($"/api/agents/{agentId}/external-cli/acknowledge-terms", null, Ct);
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
        var acknowledged = (await first.Content.ReadFromJsonAsync<ExternalCliStatusDto>(OtomoJson.Options, Ct))!.TermsAcknowledgedAt;
        acknowledged.ShouldNotBeNull();
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await client.PostAsync($"/api/agents/{agentId}/external-cli/acknowledge-terms", null, Ct);
        (await again.Content.ReadFromJsonAsync<ExternalCliStatusDto>(OtomoJson.Options, Ct))!.TermsAcknowledgedAt.ShouldBe(acknowledged);
    }

    [Fact]
    public async Task Open_in_terminal_resumes_the_threads_vendor_session_in_the_workspace()
    {
        var (app, client, token, agentId, sandboxId) = await SetUpAsync();
        await using var _ = app;
        using var __ = client;
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        await using (var db = app.CreateDbContext())
        {
            (await db.Threads.FindAsync([thread.Id], Ct))!.ExternalSessionId = "sess-42";
            await db.SaveChangesAsync(Ct);
        }

        var response = await client.PostAsync($"/api/threads/{thread.Id}/external-terminal", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var launch = (await response.Content.ReadFromJsonAsync<TerminalLaunchDto>(OtomoJson.Options, Ct))!;
        (launch.SandboxId, launch.Command).ShouldBe((sandboxId, "cd /home/agent/workspace && claude --resume sess-42"));

        await app.Manager().GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        var ws = app.Server.CreateWebSocketClient();
        using (var socket = await ws.ConnectAsync(new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal?session={launch.Session}&access_token={token}"), Ct))
        {
            await ReceiveTextAsync(socket, "$ ");
        }
        session.TerminalCommands.ShouldContain((launch.Session, (string?)launch.Command));

        // Native agents' threads have no vendor session.
        var native = await RuntimeTestApp.CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Native");
        var nativeThread = await RuntimeTestApp.CreateThreadAsync(client, native);
        (await client.PostAsync($"/api/threads/{nativeThread.Id}/external-terminal", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Native_agents_have_no_cli_status()
    {
        await using var app = SandboxTestApp.Create();
        var (client, agentId, _) = await SandboxTestApp.SetUpAsync(app);
        var response = await client.GetAsync($"/api/agents/{agentId}/external-cli", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("external_cli_not_configured");
        (await client.PostAsync($"/api/agents/{agentId}/external-cli/sign-in", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    internal static async Task<string> ReceiveTextAsync(WebSocket socket, string until)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!text.ToString().Contains(until, StringComparison.Ordinal))
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        return text.ToString();
    }
}
