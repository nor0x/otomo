using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Runtime.SessionSecrets;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Otomo.Server.Secrets;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// AE-03: agent secret variables reach the agent's <c>shell</c> commands and CLI launches, resolved at the moment of use,
/// under the thread's session secrets; the context lists them, approvals name them, and <c>request_secret</c> knows them
/// (spec 32 §6.1–§6.4).
/// </summary>
public sealed class AgentSecretEnvDeliveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Random values per test run, so they can only be found where the code put them.
    private static readonly string Value = "ag3nt-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
    private static readonly string Rotated = "r0tat3d-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
    private static readonly string SessionValue = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static async Task<Guid> CreateSecretAsync(HttpClient client, string name, string value)
    {
        var response = await client.PostAsJsonAsync("/api/secrets", new { name, value, kind = "Token" }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SecretDto>(OtomoJson.Options, Ct))!.Id;
    }

    private static AgentConfig WithEnv(AgentConfig config, Dictionary<string, Guid> env) =>
        config with { Sandbox = config.Sandbox with { Enabled = true, SecretEnv = env } };

    private static async Task<Guid> SandboxOfAsync(OtomoAppFactory app, Guid agentId)
    {
        await using var db = app.CreateDbContext();
        return (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value;
    }

    private static async Task SaveEnvAsync(HttpClient client, Guid agentId, Dictionary<string, Guid> env)
    {
        var get = await client.GetAsync($"/api/agents/{agentId}", Ct);
        var agent = (await get.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!;
        var config = JsonSerializer.Deserialize<AgentConfig>(JsonSerializer.Serialize(agent.CurrentVersion.Config, OtomoJson.Options), OtomoJson.Options)!;
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{agentId}/config")
        {
            Content = JsonContent.Create(new { config = WithEnv(config, env), changeNote = "secrets" }, options: OtomoJson.Options),
        };
        request.Headers.IfMatch.Add(get.Headers.ETag!);
        var saved = await client.SendAsync(request, Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
    }

    private static void Provide(OtomoAppFactory app, Guid threadId, Guid agentId, string name, string value)
    {
        var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        app.Services.GetRequiredService<ISessionSecretStore>().Set(
            new SessionSecretInfo(name, threadId, agentId, Guid.CreateVersion7(), now, now.AddHours(1), []), System.Text.Encoding.UTF8.GetBytes(value));
    }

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
    public async Task Shell_commands_get_the_current_variables_under_the_session_secrets_and_a_note_for_missing_ones()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Pushed."),
            Turns.Tool("shell", new { command = "git push", background = true }), Turns.Text("Pushing."),
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Pushed again."),
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Hm."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var agentId = await CreateAgentAsync(client, WithEnv(SandboxTestApp.SandboxConfig(), new() { ["GITHUB_TOKEN"] = token }), "Pusher");
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        var thread = await CreateThreadAsync(client, agentId);

        // 1. The variable is the command's own.
        var run = (await SubmitAsync(client, thread.Id, "push")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);
        session.ExecCalls.Single(c => c.Command == "git push").Env.ShouldBe(new Dictionary<string, string> { ["GITHUB_TOKEN"] = Value });
        var system = models.For(ModelId).Requests[0].Messages[0].Text;
        system.ShouldContain("GITHUB_TOKEN — agent setting; $GITHUB_TOKEN in shell commands");
        system.ShouldNotContain(Value);

        // 2. A saved change applies to the next command, also in the background; nothing needs a rebuild.
        var rotated = await CreateSecretAsync(client, "Rotated token", Rotated);
        await SaveEnvAsync(client, agentId, new() { ["GITHUB_TOKEN"] = rotated });
        run = (await SubmitAsync(client, thread.Id, "push in the background")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);
        session.ProcessCalls.Single(p => p.Command == "git push").Env!["GITHUB_TOKEN"].ShouldBe(Rotated);

        // 3. A session secret of the same name wins in its conversation.
        Provide(app, thread.Id, agentId, "GITHUB_TOKEN", SessionValue);
        run = (await SubmitAsync(client, thread.Id, "push with the session token")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);
        session.ExecCalls.Where(c => c.Command == "git push").Last().Env!["GITHUB_TOKEN"].ShouldBe(SessionValue);
        app.Services.GetRequiredService<ISessionSecretStore>().Remove(thread.Id, agentId, "GITHUB_TOKEN");

        // 4. A secret that is gone: the command runs without it, and the result and the context say so.
        await SaveEnvAsync(client, agentId, new() { ["GITHUB_TOKEN"] = rotated, ["DB_PASSWORD"] = token });
        await using (var db = app.CreateDbContext())
        {
            await db.Secrets.Where(s => s.Id == token).ExecuteDeleteAsync(Ct);
        }
        run = (await SubmitAsync(client, thread.Id, "push once more")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);
        session.ExecCalls.Where(c => c.Command == "git push").Last().Env.ShouldBe(new Dictionary<string, string> { ["GITHUB_TOKEN"] = Rotated });
        var requests = models.For(ModelId).Requests;
        requests[^1].Messages.Last(m => m.Role == Microsoft.Extensions.AI.ChatRole.Tool).Contents
            .OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!
            .ShouldContain("$DB_PASSWORD is not set because its secret is missing");
        requests[^2].Messages[0].Text.ShouldContain("DB_PASSWORD — agent setting; not set (missing secret)");

        // The values are nowhere in the agent's config versions or the thread.
        await using (var db = app.CreateDbContext())
        {
            var configs = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agentId).Select(v => v.Config).ToListAsync(Ct);
            configs.ShouldAllBe(c => !JsonSerializer.Serialize(c, OtomoJson.Options).Contains(Value) && !JsonSerializer.Serialize(c, OtomoJson.Options).Contains(Rotated));
        }
        var entries = JsonSerializer.Serialize(await EntriesAsync(client, thread.Id), OtomoJson.Options);
        entries.ShouldNotContain(Value);
        entries.ShouldNotContain(Rotated);
    }

    [Fact]
    public async Task A_model_key_mapped_before_it_became_one_is_not_delivered()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("shell", new { command = "env" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "Shared", Value);
        var agentId = await CreateAgentAsync(client, WithEnv(SandboxTestApp.SandboxConfig(), new() { ["SHARED_KEY"] = token }), "Pusher");
        await using (var db = app.CreateDbContext())
        {
            (await db.ProviderConnections.SingleAsync(c => c.Id == ConnectionId, Ct)).ApiKeySecretId = token;
            await db.SaveChangesAsync(Ct);
        }
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        var thread = await CreateThreadAsync(client, agentId);

        var run = (await SubmitAsync(client, thread.Id, "show env")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed, RunStatus.Failed);

        session.ExecCalls.Single(c => c.Command == "env").Env.ShouldBeNull();
    }

    [Fact]
    public async Task The_approval_of_a_shell_call_names_the_agent_secrets_it_uses()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("shell", new { command = "curl -H \"Authorization: Bearer ${GITHUB_TOKEN}\" https://api.github.com/user && echo $DB_PASSWORD $NPM_TOKEN" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var config = WithEnv(SandboxTestApp.SandboxConfig(), new() { ["GITHUB_TOKEN"] = token, ["NPM_TOKEN"] = token, ["UNUSED"] = token });
        var agentId = await CreateAgentAsync(client, config, "Builder", approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        Provide(app, thread.Id, agentId, "NPM_TOKEN", SessionValue);

        await SubmitAsync(client, thread.Id, "Who am I on GitHub?");
        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Approval);

        pending.Payload.GetProperty("agentSecrets").EnumerateArray().Select(e => e.GetString()).ShouldBe(["GITHUB_TOKEN"]);
        pending.Payload.GetProperty("sessionSecrets").EnumerateArray().Select(e => e.GetString()).ShouldBe(["NPM_TOKEN"]);
        pending.Payload.GetRawText().ShouldNotContain(Value);
    }

    [Fact]
    public async Task Request_secret_reports_an_agent_variable_as_available_and_asks_only_to_replace_it()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("request_secret", new { name = "GITHUB_TOKEN", reason = "To push." }),
            Turns.Tool("request_secret", new { name = "GITHUB_TOKEN", reason = "The token from your settings is expired.", replace = true }),
            Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var agentId = await CreateAgentAsync(client, WithEnv(SandboxTestApp.SandboxConfig(), new() { ["GITHUB_TOKEN"] = token }), "Pusher");
        var thread = await CreateThreadAsync(client, agentId);

        await SubmitAsync(client, thread.Id, "push");
        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Secret);
        pending.Payload.GetProperty("overridesAgentSecret").GetBoolean().ShouldBeTrue();
        pending.Payload.GetProperty("replaces").GetBoolean().ShouldBeFalse();

        var first = (await EntriesAsync(client, thread.Id)).Items.First(e => e.Type == Otomo.Core.Entries.EntryTypes.ToolResult);
        var text = first.Payload.GetRawText();
        text.ShouldContain("available");
        text.ShouldContain("agent");
        text.ShouldNotContain(Value);
        await using var db = app.CreateDbContext();
        (await db.InputRequests.CountAsync(r => r.Kind == InputRequestKind.Secret, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task A_cli_launch_gets_the_variables_in_its_env_and_session_secrets_win_through_env_files()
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
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var npm = await CreateSecretAsync(client, "npm token", Rotated);
        var config = ExternalCliEndpointTests.ExternalConfig(ExternalCliKind.ClaudeCode);
        config = config with { Harness = config.Harness with { ExternalCli = config.Harness.ExternalCli! with { Auth = ExternalCliAuth.Account } } };
        var agentId = await CreateAgentAsync(client, WithEnv(config, new() { ["GITHUB_TOKEN"] = token, ["NPM_TOKEN"] = npm }), "Claude");
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        session.AddFile($"{CliAccountPaths.CliBin(ExternalCliKind.ClaudeCode)}/claude", "#!/bin/sh\n# fake\n", "0755");
        session.AddFile(CliAccountPaths.ClaudeToken, "fake\n", "0600");
        var thread = await CreateThreadAsync(client, agentId);
        Provide(app, thread.Id, agentId, "NPM_TOKEN", SessionValue);

        var runId = (await SubmitAsync(client, thread.Id, "hi")).RunId;
        var run = await WaitForRunAsync(client, runId, RunStatus.Completed, RunStatus.Failed);
        run.Status.ShouldBe(RunStatus.Completed, run.ErrorCode + " " + run.ErrorMessage);

        var spec = session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        spec.Env!["GITHUB_TOKEN"].ShouldBe(Value);
        spec.Env.Keys.ShouldNotContain("NPM_TOKEN");
        spec.EnvFiles!["NPM_TOKEN"].ShouldBe(SessionSecretFiles.PathOf(thread.Id, "NPM_TOKEN"));
        spec.Command.ShouldNotContain(Value);
    }

    /// <summary>Answers like bash: <c>echo $GITHUB_TOKEN</c>, and with <c>| base64</c> its base64 (with the newline).</summary>
    private static ExecResult? Echo(ExecRequest request)
    {
        var value = request.Env?.GetValueOrDefault("GITHUB_TOKEN") ?? "";
        var stdout = request.Command.Contains("| base64", StringComparison.Ordinal)
            ? Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value + "\n")) + "\n"
            : value + "\n";
        return new ExecResult(0, stdout, "", 5, false, false);
    }

    [Fact]
    public async Task Output_that_echoes_an_agent_secret_is_stored_with_the_marker_until_the_secret_changes()
    {
        const string marker = "[secret:GITHUB_TOKEN]";
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN" }),
            Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN | base64" }),
            Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var agentId = await CreateAgentAsync(client, WithEnv(SandboxTestApp.SandboxConfig(), new() { ["GITHUB_TOKEN"] = token }), "Pusher");
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        session.OnExec(Echo);
        var thread = await CreateThreadAsync(client, agentId);
        var other = await CreateThreadAsync(client, agentId);
        var redactor = app.Services.GetRequiredService<ISecretRedactor>();

        var run = (await SubmitAsync(client, thread.Id, "Check the token")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);

        // What the model saw and what the thread stores: the marker, not the value or its base64.
        var requests = models.For(ModelId).Requests;
        string Output(int i) => requests[i].Messages.Last(m => m.Role == Microsoft.Extensions.AI.ChatRole.Tool).Contents
            .OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!;
        Output(1).ShouldContain(marker);
        Output(2).ShouldContain(marker);
        var base64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Value + "\n")).TrimEnd('=');
        Output(2).ShouldNotContain(base64);
        requests.ShouldAllBe(r => !r.Messages.Any(m => m.Text.Contains(Value, StringComparison.Ordinal)));
        var entries = JsonSerializer.Serialize(await EntriesAsync(client, thread.Id), OtomoJson.Options);
        entries.ShouldNotContain(Value);
        entries.ShouldNotContain(base64);
        entries.ShouldContain(marker);
        // The no-leak search of spec 30 §10: no file of the data directory (database, logs, harness storage) has it.
        SessionSecretServerTests.FilesContaining(app.DataDir, Value).ShouldBeEmpty();

        // Registered for the thread the value was used in only.
        redactor.Redact(thread.Id, Value).ShouldBe(marker);
        redactor.Redact(other.Id, Value).ShouldBe(Value);

        // Rotating the secret ends the registration of the old value.
        var get = await client.GetAsync($"/api/secrets/{token}", Ct);
        using var put = new HttpRequestMessage(HttpMethod.Put, $"/api/secrets/{token}") { Content = JsonContent.Create(new { value = Rotated }, options: OtomoJson.Options) };
        put.Headers.IfMatch.Add(get.Headers.ETag!);
        (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        redactor.Redact(thread.Id, Value).ShouldBe(Value);
    }

    [Fact]
    public async Task Saving_other_variables_ends_the_registrations_and_saving_the_same_ones_keeps_them()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("shell", new { command = "echo $GITHUB_TOKEN" }), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var token = await CreateSecretAsync(client, "GitHub token", Value);
        var agentId = await CreateAgentAsync(client, WithEnv(SandboxTestApp.SandboxConfig(), new() { ["GITHUB_TOKEN"] = token }), "Pusher");
        app.Provider().Session(await SandboxOfAsync(app, agentId)).OnExec(Echo);
        var thread = await CreateThreadAsync(client, agentId);
        var redactor = app.Services.GetRequiredService<ISecretRedactor>();
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Check")).RunId, RunStatus.Completed);
        redactor.Redact(thread.Id, Value).ShouldBe("[secret:GITHUB_TOKEN]");

        await SaveEnvAsync(client, agentId, new() { ["GITHUB_TOKEN"] = token });
        redactor.Redact(thread.Id, Value).ShouldBe("[secret:GITHUB_TOKEN]");

        await SaveEnvAsync(client, agentId, new() { ["GH_TOKEN"] = token });
        redactor.Redact(thread.Id, Value).ShouldBe(Value);
    }

    private static Task<HttpResponseMessage> ProvideAsync(HttpClient client, Guid id, string value, bool keep) =>
        client.PostAsJsonAsync($"/api/input-requests/{id}/secret", new { value, keepForAgent = keep }, OtomoJson.Options, Ct);

    [Fact]
    public async Task Keep_for_this_agent_stores_a_secret_and_a_version_and_the_next_run_gets_the_variable()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("request_secret", new { name = "GITHUB_TOKEN", reason = "To push." }),
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Pushed."),
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Pushed again."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var config = SandboxTestApp.SandboxConfig();
        config = config with { Tools = config.Tools with { EnabledBuiltins = [.. config.Tools.EnabledBuiltins.Append("request_secret").Distinct()] } };
        var agentId = await CreateAgentAsync(client, config, "Coder");
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        var thread = await CreateThreadAsync(client, agentId);

        var run = (await SubmitAsync(client, thread.Id, "push")).RunId;
        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Secret);
        pending.Payload.GetProperty("canKeepForAgent").GetBoolean().ShouldBeTrue();
        (await ProvideAsync(client, pending.Id, Value, keep: true)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitForRunAsync(client, run, RunStatus.Completed);

        // The answer says it was kept; a Token secret named after the variable and the agent; a version by the user.
        var answered = (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!;
        answered.Response!.Value.GetProperty("keptForAgent").GetString().ShouldBe("Coder");
        answered.Response!.Value.GetRawText().ShouldNotContain(Value);
        var secrets = (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!;
        var kept = secrets.Single(s => s.Name == "GITHUB_TOKEN (Coder)");
        kept.Kind.ShouldBe(SecretKind.Token);
        kept.UsedBy.ShouldBe([new SecretUsageDto("agent", agentId, "Coder", "sandbox")]);
        await using (var db = app.CreateDbContext())
        {
            var version = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agentId).OrderByDescending(v => v.Number).FirstAsync(Ct);
            version.Number.ShouldBe(2);
            version.ChangeNote.ShouldBe("Kept GITHUB_TOKEN from a conversation");
            version.CreatedByUserId.ShouldNotBeNull();
            version.Config.Sandbox.SecretEnv.ShouldBe(new Dictionary<string, Guid> { ["GITHUB_TOKEN"] = kept.Id });
        }

        // The session secret is gone, the agent variable stays: a new conversation's command has it.
        app.Services.GetRequiredService<ISessionSecretStore>().RemoveThread(thread.Id);
        var other = await CreateThreadAsync(client, agentId);
        run = (await SubmitAsync(client, other.Id, "push again")).RunId;
        await WaitForRunAsync(client, run, RunStatus.Completed);
        session.ExecCalls.Where(c => c.Command == "git push").Last().Env.ShouldBe(new Dictionary<string, string> { ["GITHUB_TOKEN"] = Value });

        // Keeping again finds the next free name.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var keeper = scope.ServiceProvider.GetRequiredService<IAgentSecretKeeper>();
            (await keeper.KeepAsync(agentId, "GITHUB_TOKEN", Rotated, Ct)).ShouldBe("Coder");
        }
        (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!
            .Select(s => s.Name).ShouldContain("GITHUB_TOKEN (Coder) 2");
    }

    [Fact]
    public async Task A_config_that_cant_be_saved_deletes_the_new_secret_and_keeps_the_session_secret()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("request_secret", new { name = "GITHUB_TOKEN", reason = "To push." }),
            Turns.Tool("shell", new { command = "git push" }), Turns.Text("Pushed."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        // Already at the limit of secret variables: one more can't be saved.
        var filler = await CreateSecretAsync(client, "Filler", Rotated);
        var env = Enumerable.Range(0, AgentConfigValidator.MaxSecretEnv).ToDictionary(i => $"VAR_{i}", _ => filler);
        var config = WithEnv(SandboxTestApp.SandboxConfig(), env);
        config = config with { Tools = config.Tools with { EnabledBuiltins = [.. config.Tools.EnabledBuiltins.Append("request_secret").Distinct()] } };
        var agentId = await CreateAgentAsync(client, config, "Coder");
        var session = app.Provider().Session(await SandboxOfAsync(app, agentId));
        var thread = await CreateThreadAsync(client, agentId);

        var run = (await SubmitAsync(client, thread.Id, "push")).RunId;
        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Secret);
        var response = await ProvideAsync(client, pending.Id, Value, keep: true);

        await response.ShouldBeProblemAsync(HttpStatusCode.Conflict, "agent_config_changed");
        await WaitForRunAsync(client, run, RunStatus.Completed);
        (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!
            .Select(s => s.Name).ShouldBe(["Filler"]);
        await using (var db = app.CreateDbContext())
        {
            (await db.AgentVersions.CountAsync(v => v.AgentId == agentId, Ct)).ShouldBe(1);
        }
        var answered = (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!;
        answered.Response!.Value.GetProperty("notKept").GetBoolean().ShouldBeTrue();
        // The session secret still works in this conversation.
        session.ExecCalls.Single(c => c.Command == "git push").Env!["GITHUB_TOKEN"].ShouldBe(Value);
    }

    [Fact]
    public async Task Keeping_is_refused_for_an_agent_without_a_sandbox()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", new { name = "API_KEY", reason = "For the API.", allowedHosts = new[] { "api.example.com" } }), Turns.Text("Ok."));
        await using var app = SandboxTestApp.Create(models);
        await AddConnectionAsync(app);
        var client = await app.AuthenticatedClientAsync();
        var config = new AgentConfig { Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet.Append("request_secret").Distinct()] } };
        var agentId = await CreateAgentAsync(client, config, "Fetcher");
        var thread = await CreateThreadAsync(client, agentId);

        await SubmitAsync(client, thread.Id, "call the API");
        var pending = await PendingAsync(client, thread.Id, InputRequestKind.Secret);
        pending.Payload.GetProperty("canKeepForAgent").GetBoolean().ShouldBeFalse();

        await (await ProvideAsync(client, pending.Id, Value, keep: true)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "keep_not_allowed");
        (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();
    }
}
