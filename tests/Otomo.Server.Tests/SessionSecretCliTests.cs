using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Core.Inputs;
using Otomo.Runtime.SessionSecrets;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>SS-07: session secrets for external CLI agents: <c>request_secret</c> on otomo's MCP server, tmpfs files, <c>EnvFiles</c> (spec 30 §6.4).</summary>
public sealed class SessionSecretCliTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A random value per test run, so it can only be found where the code put it.
    private static readonly string Value = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static async Task<InputRequestDto> PendingAsync(HttpClient client, Guid threadId, InputRequestKind kind)
    {
        InputRequestDto? found = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={threadId}", OtomoJson.Options, Ct))!;
            found = page.Items.FirstOrDefault(r => r.Kind == kind);
            return found is not null;
        }, $"a pending {kind} request");
        return found!;
    }

    [Fact]
    public async Task The_mcp_tool_holds_the_call_writes_the_file_and_forgetting_deletes_it()
    {
        var models = new ScriptedModels();
        // The run waits on a question, so it is active while the "CLI" calls otomo's MCP server.
        models.Script(Turns.Tool("ask_user", new { question = "Keep going?" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Push the fix")).RunId;
        await PendingAsync(client, thread.Id, InputRequestKind.Question);
        var session = app.Provider().Session(sandboxId);

        using var bridge = OtomoMcpServerTests.BridgeClient(app, agentId);
        await using var mcp = await OtomoMcpServerTests.ConnectAsync(bridge, runId);
        var arguments = new Dictionary<string, object?> { ["name"] = "GITHUB_TOKEN", ["reason"] = "To push the branch." };
        var call = mcp.CallToolAsync("request_secret", arguments, cancellationToken: Ct).AsTask();

        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Secret);
        pending.Payload.GetProperty("source").GetString().ShouldBe(SecretSources.Bridge);
        pending.Payload.GetProperty("name").GetString().ShouldBe("GITHUB_TOKEN");
        call.IsCompleted.ShouldBeFalse();
        (await client.PostAsJsonAsync($"/api/input-requests/{pending.Id}/secret", new { value = Value }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var result = await call;
        (result.IsError ?? false).ShouldBeFalse(OtomoMcpServerTests.Text(result));
        var text = OtomoMcpServerTests.Text(result);
        text.ShouldNotContain(Value);
        var json = JsonElement.Parse(text);
        json.GetProperty("status").GetString().ShouldBe("provided");
        var path = SessionSecretFiles.PathOf(thread.Id, "GITHUB_TOKEN");
        path.ShouldBe($"/run/otomo/secrets/{thread.Id}/GITHUB_TOKEN");
        json.GetProperty("use").GetString()!.ShouldContain($"$(cat {path})");
        session.ReadText(path).ShouldBe(Value);
        session.ModeOf(path).ShouldBe(Convert.ToInt32("600", 8));

        // Asked again: available, the file is still there.
        var again = JsonElement.Parse(OtomoMcpServerTests.Text(await mcp.CallToolAsync("request_secret", arguments, cancellationToken: Ct)));
        again.GetProperty("status").GetString().ShouldBe("available");

        // Forgetting deletes the file in the running sandbox.
        var cleaner = app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<SessionSecretFileCleaner>().Single();
        var before = cleaner.Handled;
        (await client.DeleteAsync($"/api/threads/{thread.Id}/session-secrets/{agentId}/GITHUB_TOKEN", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitUntilAsync(() => Task.FromResult(cleaner.Handled > before), "the cleaner");
        session.FileExists(path).ShouldBeFalse();
        SessionSecretServerTests.FilesContaining(app.DataDir, Value).ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_a_run_the_tool_is_refused()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (_, agentId, _) = await SandboxTestApp.SetUpAsync(app);
        using var bridge = OtomoMcpServerTests.BridgeClient(app, agentId);
        await using var mcp = await OtomoMcpServerTests.ConnectAsync(bridge);

        var refused = await mcp.CallToolAsync("request_secret", new Dictionary<string, object?> { ["name"] = "GITHUB_TOKEN", ["reason"] = "x" }, cancellationToken: Ct);

        (refused.IsError ?? false).ShouldBeTrue();
        OtomoMcpServerTests.Text(refused).ShouldContain("run_required");
    }

    [Fact]
    public async Task A_cli_launch_gets_the_threads_secrets_as_env_files_written_to_the_tmpfs()
    {
        var app = SandboxTestApp.Create(new() { [SandboxServiceCollectionExtensions.FakeCliDirKey] = Path.GetTempPath() });
        await using var disposable = app;
        app.ExtraServices = services => services.Remove(services.Single(d => d.ImplementationType == typeof(SandboxReaperService)));
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        await using (var db = app.CreateDbContext())
        {
            var account = new CliAccount
            {
                Name = "Claude account",
                Cli = ExternalCliKind.ClaudeCode,
                IsDefault = true,
                Status = CliAccountStatus.SignedIn,
                TermsAcknowledgedAt = app.Clock.GetUtcNow(),
            };
            account.VolumeName = SandboxNames.AccountVolume(account.Id);
            db.CliAccounts.Add(account);
            await db.SaveChangesAsync(Ct);
        }
        var config = ExternalCliEndpointTests.ExternalConfig(ExternalCliKind.ClaudeCode);
        config = config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { Auth = ExternalCliAuth.Account } } };
        var agentId = await CreateAgentAsync(client, config, "Claude");
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            sandboxId = (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value;
        }
        var session = app.Provider().Session(sandboxId);
        session.AddFile($"{CliAccountPaths.CliBin(ExternalCliKind.ClaudeCode)}/claude", "#!/bin/sh\n# fake\n", "0755");
        session.AddFile(CliAccountPaths.ClaudeToken, "fake\n", "0600");
        var thread = await CreateThreadAsync(client, agentId);
        var other = await CreateThreadAsync(client, agentId);
        var now = app.Clock.GetUtcNow();
        var store = app.Services.GetRequiredService<ISessionSecretStore>();
        store.Set(new SessionSecretInfo("GITHUB_TOKEN", thread.Id, agentId, Guid.CreateVersion7(), now, now.AddHours(1), []), System.Text.Encoding.UTF8.GetBytes(Value));
        store.Set(new SessionSecretInfo("OTHER_TOKEN", other.Id, agentId, Guid.CreateVersion7(), now, now.AddHours(1), []), "other-thread-sample-value"u8);

        var runId = (await SubmitAsync(client, thread.Id, "hi")).RunId;
        var run = await WaitForRunAsync(client, runId, RunStatus.Completed, RunStatus.Failed);
        run.Status.ShouldBe(RunStatus.Completed, run.ErrorCode + " " + run.ErrorMessage);

        var spec = session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        var path = SessionSecretFiles.PathOf(thread.Id, "GITHUB_TOKEN");
        spec.EnvFiles.ShouldNotBeNull();
        spec.EnvFiles["GITHUB_TOKEN"].ShouldBe(path);
        spec.EnvFiles["CLAUDE_CODE_OAUTH_TOKEN"].ShouldBe(CliAccountPaths.ClaudeToken);
        spec.EnvFiles.Keys.ShouldNotContain("OTHER_TOKEN");
        spec.Env!.Values.ShouldNotContain(Value);
        spec.Command.ShouldNotContain(Value);
        session.ReadText(path).ShouldBe(Value);
        session.ModeOf(path).ShouldBe(Convert.ToInt32("600", 8));
        session.FileExists(SessionSecretFiles.PathOf(other.Id, "OTHER_TOKEN")).ShouldBeFalse();
    }

    [Fact]
    public async Task Reconnecting_to_a_sandbox_that_kept_running_empties_its_secrets_folder()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var manager = app.Manager();
        await manager.GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        bool Cleared() => session.ExecCalls.Any(e => e.Command.Contains($"find {SandboxdApi.SessionSecretsPath} -mindepth 1 -delete", StringComparison.Ordinal));
        Cleared().ShouldBeFalse(); // a freshly started container has an empty tmpfs

        // As after a server restart: the container runs on, the server connects again.
        await manager.ForgetAsync(sandboxId);
        await manager.GetSessionAsync(agentId, Ct);
        Cleared().ShouldBeTrue();
        manager.TryGetLiveSessionOfAgent(agentId).ShouldNotBeNull();
    }
}
