using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Sandbox;
using Otomo.Sandbox.Docker;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>SB-10: <see cref="SandboxManager"/> with the fake provider (spec 09 §6.3).</summary>
public sealed class SandboxManagerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Sandbox> RowAsync(OtomoAppFactory app, Guid sandboxId)
    {
        await using var db = app.CreateDbContext();
        return (await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct))!;
    }

    [Fact]
    public async Task Two_concurrent_GetSessionAsync_calls_provision_once()
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var provider = app.Provider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.EnsureGate = c => release.Task.WaitAsync(c);
        var manager = app.Manager();

        var first = manager.GetSessionAsync(agentId, Ct);
        var second = manager.GetSessionAsync(agentId, Ct);
        await WaitUntilAsync(() => Task.FromResult(provider.EnsureCalls == 1), "the first provisioning");
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Provisioning);
        await Task.Delay(100, Ct);
        provider.EnsureCalls.ShouldBe(1);
        release.SetResult();

        var sessions = await Task.WhenAll(first, second);
        sessions[0].ShouldBeSameAs(sessions[1]);
        provider.EnsureCalls.ShouldBe(1);
        var row = await RowAsync(app, sandboxId);
        row.Status.ShouldBe(SandboxStatus.Running);
        row.ProviderRef.ShouldNotBeNull();
        row.ImageTag.ShouldBe(SandboxOptions.DevBaseImage);
        row.LastActiveAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Status_events_follow_provisioning_and_a_dead_container_is_provisioned_again()
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var events = new ConcurrentQueue<SandboxStatusEvent>();
        app.Manager().StatusChanged += events.Enqueue;

        await app.Manager().GetSessionAsync(agentId, Ct);
        events.Select(e => e.Status).ShouldBe([SandboxStatus.Provisioning, SandboxStatus.Running]);
        events.ShouldAllBe(e => e.SandboxId == sandboxId && e.AgentId == agentId);

        // A healthy live sandbox is reused without provisioning.
        var calls = app.Provider().EnsureCalls;
        await app.Manager().GetSessionAsync(agentId, Ct);
        app.Provider().EnsureCalls.ShouldBe(calls);

        // The container died behind otomo's back: the health check fails and the next call provisions again.
        var session = app.Provider().Session(sandboxId);
        session.Failure = new OtomoException("sandbox_unavailable", "gone", 503);
        app.Provider().EnsureGate = _ =>
        {
            session.Failure = null;
            return Task.CompletedTask;
        };
        await app.Manager().GetSessionAsync(agentId, Ct);
        app.Provider().EnsureCalls.ShouldBe(calls + 1);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);
    }

    [Theory]
    [InlineData(SandboxProvisioningException.HealthTimeout)]
    [InlineData(SandboxProvisioningException.ImageBuildFailed)]
    [InlineData(SandboxProvisioningException.ContainerStartFailed)]
    public async Task Provisioning_failures_set_Failed_with_the_code_and_throw_sandbox_unavailable(string code)
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        app.Provider().EnsureFailure = new SandboxProvisioningException(code, "It broke.");

        var ex = await Should.ThrowAsync<OtomoException>(() => app.Manager().GetSessionAsync(agentId, Ct));
        ex.ErrorCode.ShouldBe("sandbox_unavailable");
        ex.StatusCode.ShouldBe(503);
        ex.Details["reason"].ShouldBe(code);
        var row = await RowAsync(app, sandboxId);
        row.Status.ShouldBe(SandboxStatus.Failed);
        row.LastErrorCode.ShouldBe(code);
        row.LastErrorMessage.ShouldBe("It broke.");

        // The next call tries again and clears the error.
        app.Provider().EnsureFailure = null;
        await app.Manager().GetSessionAsync(agentId, Ct);
        row = await RowAsync(app, sandboxId);
        row.Status.ShouldBe(SandboxStatus.Running);
        row.LastErrorCode.ShouldBeNull();
    }

    [Fact]
    public async Task A_failing_setup_script_is_setup_failed()
    {
        await using var app = SandboxTestApp.Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Broken setup", setupScript = "exit 1" });
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        app.Provider().ConfigureSession = s => s.OnExec(".otomo/setup-", "", exitCode: 1, stderr: "nope");

        var ex = await Should.ThrowAsync<OtomoException>(() => app.Manager().GetSessionAsync(agentId, Ct));
        ex.Details["reason"].ShouldBe(SandboxProvisioningException.SetupFailed);
        (await RowAsync(app, sandboxId)).LastErrorCode.ShouldBe(SandboxProvisioningException.SetupFailed);
    }

    [Fact]
    public async Task The_launch_gets_template_env_resolved_secrets_and_agent_ids_but_never_a_model_api_key()
    {
        await using var app = SandboxTestApp.Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new
        {
            name = "Env",
            envVars = new Dictionary<string, string> { ["MODE"] = "dev" },
            secretEnvVars = new Dictionary<string, object> { ["GH_TOKEN"] = new { value = "ghp_value_for_the_sandbox" } },
        });
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);

        await app.Manager().GetSessionAsync(agentId, Ct);
        app.Provider().Launches.TryPeek(out var launched).ShouldBeTrue();
        launched.SandboxId.ShouldBe(sandboxId);
        launched.Launch.Hostname.ShouldBe("builder");
        launched.Launch.Environment["MODE"].ShouldBe("dev");
        launched.Launch.Environment["GH_TOKEN"].ShouldBe("ghp_value_for_the_sandbox");
        launched.Launch.Environment["OTOMO_AGENT_ID"].ShouldBe(agentId.ToString());
        launched.Launch.Environment["OTOMO_SANDBOX_ID"].ShouldBe(sandboxId.ToString());

        // A secret that is a model provider's API key never goes into a sandbox (D5).
        Guid keyId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            keyId = (await secrets.CreateAsync("MODEL_KEY", "sk-model-key-never-in-sandbox", SecretKind.ApiKey, null, Ct)).Id;
        }
        await using (var db = app.CreateDbContext())
        {
            var connection = await db.ProviderConnections.FirstAsync(c => c.Id == ConnectionId, Ct);
            connection.ApiKeySecretId = keyId;
            var row = await db.SandboxTemplates.FirstAsync(t => t.Id == template.Id, Ct);
            row.SecretEnvVars = new Dictionary<string, Guid> { ["OPENAI_API_KEY"] = keyId };
            row.Revision = row.ComputeRevision();
            await db.SaveChangesAsync(Ct);
        }
        var launches = app.Provider().Launches.Count;
        var ex = await Should.ThrowAsync<OtomoException>(() => app.Manager().EnsureRunningAsync(sandboxId, recreate: true, Ct));
        ex.ErrorCode.ShouldBe("model_key_in_sandbox");
        app.Provider().Launches.Count.ShouldBe(launches);
        app.Provider().Launches.ShouldAllBe(l => !l.Launch.Environment.Values.Contains("sk-model-key-never-in-sandbox"));
    }

    [Fact]
    public async Task An_agent_without_a_sandbox_gets_sandbox_disabled()
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId) = await SetUpAsync(app);

        var ex = await Should.ThrowAsync<OtomoException>(() => app.Manager().GetSessionAsync(agentId, Ct));
        ex.ErrorCode.ShouldBe("sandbox_disabled");
        ex.StatusCode.ShouldBe(409);
    }

    [Fact]
    public async Task Touch_is_debounced_to_once_per_30_seconds()
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        var session = await app.Manager().GetSessionAsync(agentId, Ct);
        var started = (await RowAsync(app, sandboxId)).LastActiveAt!.Value;

        app.Clock.Advance(TimeSpan.FromSeconds(10));
        await session.ListAsync("", 1, null, Ct);
        await Task.Delay(100, Ct);
        (await RowAsync(app, sandboxId)).LastActiveAt.ShouldBe(started);

        app.Clock.Advance(TimeSpan.FromSeconds(25));
        await session.ListAsync("", 1, null, Ct);
        await WaitUntilAsync(async () => (await RowAsync(app, sandboxId)).LastActiveAt > started, "LastActiveAt to move");
        (await RowAsync(app, sandboxId)).LastActiveAt.ShouldBe(started.AddSeconds(35));
    }

    [Fact]
    public async Task Stop_and_delete_data_update_the_row()
    {
        await using var app = SandboxTestApp.Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        await app.Manager().GetSessionAsync(agentId, Ct);

        await app.Manager().StopAsync(sandboxId, SandboxStatus.Stopped, Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Stopped);
        app.Provider().RunningSandboxes.ShouldBeEmpty();
        app.Manager().IsLive(sandboxId).ShouldBeFalse();

        await app.Manager().DeleteDataAsync(sandboxId, Ct);
        var row = await RowAsync(app, sandboxId);
        row.Status.ShouldBe(SandboxStatus.None);
        row.ProviderRef.ShouldBeNull();
        row.TemplateRevision.ShouldBe("");
        app.Provider().HasContainer(sandboxId).ShouldBeFalse();
    }

    [Fact]
    public async Task Meta_reports_the_detected_engine()
    {
        await using (var app = SandboxTestApp.Create())
        {
            using var client = app.CreateWebClient();
            var meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);
            meta!.Features.Sandbox.ShouldBe("available");
            // The browser runs in the sandbox (spec 10): it is available with it.
            meta.Features.Browser.ShouldBe("available");

            app.Provider().EngineStatus = new EngineStatus("Docker", EngineStatus.Unavailable, Error: "socket missing");
            await app.Services.GetRequiredService<SandboxEngine>().RefreshAsync(Ct);
            meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);
            meta!.Features.Sandbox.ShouldBe("unavailable");
            meta.Features.Browser.ShouldBe("unavailable");
        }
        await using (var app = new OtomoAppFactory())
        {
            using var client = app.CreateWebClient();
            var meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);
            meta!.Features.Sandbox.ShouldBe("disabled");
            meta.Features.Browser.ShouldBe("disabled");
        }
    }

    [Fact]
    public async Task An_agent_runs_shell_commands_in_its_sandbox()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("shell", new { command = "echo hello from the sandbox" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        app.Provider().ConfigureSession = s => s.OnExec("echo hello", "hello from the sandbox\n");
        var thread = await CreateThreadAsync(client, agentId);

        var submitted = await SubmitAsync(client, thread.Id, "say hello");
        var run = await WaitForRunAsync(client, submitted.RunId);

        run.Status.ShouldBe(RunStatus.Completed, run.ErrorCode);
        var call = run.ToolCalls!.Single();
        call.ToolName.ShouldBe("shell");
        call.Status.ShouldBe(ToolCallStatus.Succeeded, call.ResultPreview);
        call.ResultPreview!.ShouldContain("hello from the sandbox");
        app.Provider().Session(sandboxId).ExecCalls.ShouldContain(c => c.Command == "echo hello from the sandbox");
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);
    }

    /// <summary>Redaction (spec 09 §8, D5): template secrets reach the sandbox, never the logs, events or API responses.</summary>
    [Fact]
    public async Task Sandbox_secrets_never_reach_logs_events_or_responses()
    {
        const string envSecret = "ghp_env_secret_value_31337";
        const string repoToken = "ghp_repo_token_value_42424";
        var sink = new CollectingSink();
        await using var app = SandboxTestApp.Create(new() { ["Serilog:MinimumLevel:Default"] = "Verbose" });
        app.ExtraServices = services => services.AddSingleton<Serilog.Core.ILogEventSink>(sink);
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new
        {
            name = "Secretive",
            setupScript = "echo \"$GH_TOKEN\"",
            secretEnvVars = new Dictionary<string, object> { ["GH_TOKEN"] = new { value = envSecret } },
            repos = new[] { new { url = "https://github.com/example/private.git", path = "private", token = repoToken } },
        });
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        app.Provider().ConfigureSession = s => s
            .OnExec("git clone", $"remote: using {repoToken}\n")
            .OnExec(".otomo/setup-", $"{envSecret} {repoToken}\n");
        var events = new ConcurrentQueue<SandboxStatusEvent>();
        app.Manager().StatusChanged += events.Enqueue;

        await app.Manager().GetSessionAsync(agentId, Ct);

        app.Provider().Launches.Single().Launch.Environment["GH_TOKEN"].ShouldBe(envSecret);
        app.Provider().Session(sandboxId).ExecCalls.ShouldContain(c => c.Env != null && c.Env.Values.Contains(repoToken));
        var logged = string.Join("\n", sink.Events.Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)
            + " " + string.Join(" ", e.Properties.Values) + " " + e.Exception));
        logged.ShouldContain("Sandbox setup");
        logged.ShouldNotContain(envSecret);
        logged.ShouldNotContain(repoToken);
        string.Join(" ", events).ShouldNotContain(envSecret);
        // A failing setup prints the secret: the stored error and the API keep it out.
        await using (var db = app.CreateDbContext())
        {
            var row = await db.SandboxTemplates.FirstAsync(t => t.Id == template.Id, Ct);
            row.SetupScript = "echo \"$GH_TOKEN\"; exit 1";
            row.Revision = row.ComputeRevision();
            await db.SaveChangesAsync(Ct);
        }
        app.Provider().Session(sandboxId).OnExec(".otomo/setup-", "", exitCode: 1, stderr: $"leaked {envSecret}");
        var failure = await Should.ThrowAsync<OtomoException>(() => app.Manager().EnsureRunningAsync(sandboxId, recreate: true, Ct));
        failure.Message.ShouldContain("leaked ***");
        failure.Message.ShouldNotContain(envSecret);
        logged = string.Join("\n", sink.Events.Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)
            + " " + string.Join(" ", e.Properties.Values) + " " + e.Exception));
        logged.ShouldNotContain(envSecret);
        logged.ShouldNotContain(repoToken);

        foreach (var url in new[] { $"/api/sandboxes/{sandboxId}", "/api/sandboxes", "/api/sandbox-templates", $"/api/sandbox-templates/{template.Id}" })
        {
            var body = await owner.GetStringAsync(url, Ct);
            body.ShouldNotContain(envSecret);
            body.ShouldNotContain(repoToken);
        }
    }
}
