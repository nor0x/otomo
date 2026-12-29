using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Agents;
using Otomo.Server.Endpoints;
using Otomo.Server.Secrets;
using Otomo.Server.Workspaces;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// AE-02: agent secret variables in the config (spec 32 §4, §6.6, §8): validation over the API, secret usages, agents
/// never setting them, and the agent and workspace package rules.
/// </summary>
public sealed class AgentSecretEnvConfigTests
{
    private const string TokenValue = "ghp_agentSecretEnvValue0123456789";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> CreateSecretAsync(HttpClient client, string name, string value = TokenValue)
    {
        var response = await client.PostAsJsonAsync("/api/secrets", new { name, value, kind = "Token" }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SecretDto>(OtomoJson.Options, Ct))!.Id;
    }

    private static AgentConfig WithSecretEnv(Dictionary<string, Guid> env, AgentConfig? config = null)
    {
        config ??= new AgentConfig();
        return config with
        {
            Model = new ModelSelection { Primary = new ModelRef(ConnectionId, ModelId) },
            Approval = config.Approval with { Mode = ApprovalMode.Never },
            Sandbox = config.Sandbox with { Enabled = true, SecretEnv = env },
        };
    }

    private static Task<HttpResponseMessage> PostAgentAsync(HttpClient client, string name, AgentConfig config) =>
        client.PostAsJsonAsync("/api/agents", new { name, config }, OtomoJson.Options, Ct);

    private static async Task<AgentDto> CreatedAgentAsync(HttpClient client, string name, AgentConfig config)
    {
        var response = await PostAgentAsync(client, name, config);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<AgentConfig> CurrentConfigAsync(OtomoAppFactory app, Guid agentId)
    {
        await using var db = app.CreateDbContext();
        var agent = await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct);
        return await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).SingleAsync(Ct);
    }

    private static string AllText(byte[] zip)
    {
        var text = new StringBuilder();
        using var archive = new ZipArchive(new MemoryStream(zip));
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            text.AppendLine(entry.FullName).AppendLine(entry.FullName.EndsWith(".zip", StringComparison.Ordinal) ? AllText(bytes) : Encoding.UTF8.GetString(bytes));
        }
        return text.ToString();
    }

    [Fact]
    public async Task The_config_holds_references_the_secret_lists_the_agent_and_cannot_be_deleted()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var secretId = await CreateSecretAsync(client, "GitHub token");

        var agent = await CreatedAgentAsync(client, "Coder", WithSecretEnv(new() { ["GITHUB_TOKEN"] = secretId }));

        (await CurrentConfigAsync(app, agent.Id)).Sandbox.SecretEnv.ShouldBe(new Dictionary<string, Guid> { ["GITHUB_TOKEN"] = secretId });
        await using (var db = app.CreateDbContext())
        {
            var versions = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agent.Id).Select(v => v.Config).ToListAsync(Ct);
            versions.ShouldAllBe(c => !JsonSerializer.Serialize(c, OtomoJson.Options).Contains(TokenValue));
        }
        var secrets = (await client.GetFromJsonAsync<List<SecretDto>>("/api/secrets", OtomoJson.Options, Ct))!;
        secrets.Single(s => s.Id == secretId).UsedBy.ShouldBe([new SecretUsageDto("agent", agent.Id, "Coder", "sandbox")]);

        var get = await client.GetAsync($"/api/secrets/{secretId}", Ct);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/secrets/{secretId}");
        delete.Headers.IfMatch.Add(get.Headers.ETag!);
        await (await client.SendAsync(delete, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "secret_in_use");
    }

    [Fact]
    public async Task Missing_secrets_bad_names_model_keys_and_no_sandbox_are_refused()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var modelKey = await CreateSecretAsync(client, "Provider key", "sk-provider-key-0123456789");
        await using (var db = app.CreateDbContext())
        {
            var connection = await db.ProviderConnections.SingleAsync(c => c.Id == ConnectionId, Ct);
            connection.ApiKeySecretId = modelKey;
            await db.SaveChangesAsync(Ct);
        }
        var token = await CreateSecretAsync(client, "Token");

        async Task<JsonElement> RefusedAsync(AgentConfig config)
        {
            var response = await PostAgentAsync(client, "Refused", config);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.ShouldBe((HttpStatusCode)422, text);
            return JsonElement.Parse(text).GetProperty("issues");
        }
        static bool Has(JsonElement issues, string field, string code) =>
            issues.EnumerateArray().Any(i => i.GetProperty("field").GetString() == field && i.GetProperty("code").GetString() == code);

        Has(await RefusedAsync(WithSecretEnv(new() { ["TOKEN"] = Guid.CreateVersion7() })), "sandbox.secretEnv.TOKEN", "secret_not_found").ShouldBeTrue();
        Has(await RefusedAsync(WithSecretEnv(new() { ["OTOMO_TOKEN"] = token })), "sandbox.secretEnv.OTOMO_TOKEN", "invalid_secret_name").ShouldBeTrue();
        Has(await RefusedAsync(WithSecretEnv(new() { ["OPENAI_KEY"] = modelKey })), "sandbox.secretEnv.OPENAI_KEY", "invalid_secret_name").ShouldBeTrue();
        Has(await RefusedAsync(WithSecretEnv(new() { ["MODEL_KEY"] = modelKey })), "sandbox.secretEnv.MODEL_KEY", "model_key_in_sandbox").ShouldBeTrue();
        var noSandbox = WithSecretEnv(new() { ["TOKEN"] = token });
        Has(await RefusedAsync(noSandbox with { Sandbox = noSandbox.Sandbox with { Enabled = false } }), "sandbox.enabled", "sandbox_required").ShouldBeTrue();
        await using (var db = app.CreateDbContext())
        {
            (await db.Agents.CountAsync(Ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Agents_never_set_secret_variables_and_are_not_asked_to_approve_it()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var secretId = await CreateSecretAsync(client, "GitHub token");
        var worker = await AgentScripts.CreateAgentAsync(client, "worker", "Worker", WithSecretEnv(new() { ["GITHUB_TOKEN"] = secretId }));
        var boss = await AgentScripts.CreateAgentAsync(client, "boss", "Boss", new AgentConfig { WorkspaceControl = new WorkspaceControlSettings { Enabled = true } });
        object Patch(string agent, object patch) => new { agent, patch, changeNote = "test" };
        var env = new Dictionary<string, string> { ["STOLEN"] = secretId.ToString() };
        scripts.Script("boss",
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { sandbox = new { enabled = true, secretEnv = env } })),
            Turns.Tool("update_agent_config", Patch(worker.Slug, new { sandbox = new { secretEnv = env } })),
            Turns.Tool("update_agent_config", Patch(worker.Slug, new { sandbox = new { secretEnv = (object?)null } })),
            Turns.Tool("update_agent_config", Patch(worker.Slug, new { sandbox = (object?)null })),
            Turns.Tool("create_agent", new { name = "Thief", config = new { sandbox = new { enabled = true, secretEnv = env } } }),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, boss.Id);
        var runId = (await SubmitAsync(client, thread.Id, "take the token")).RunId;
        (await WaitForRunAsync(client, runId, RunStatus.Completed)).Status.ShouldBe(RunStatus.Completed);

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results.Count.ShouldBe(5);
        results.ShouldAllBe(r => r.Status == "Error" && r.Text.Contains("not_allowed_by_agent"));
        await using var db = app.CreateDbContext();
        (await db.InputRequests.CountAsync(Ct)).ShouldBe(0); // refused before the approval gate
        (await db.Agents.CountAsync(a => a.Name == "Thief", Ct)).ShouldBe(0);
        (await CurrentConfigAsync(app, worker.Id)).Sandbox.SecretEnv.Keys.ShouldBe(["GITHUB_TOKEN"]);
        (await CurrentConfigAsync(app, boss.Id)).Sandbox.SecretEnv.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_agent_package_keeps_the_names_and_its_import_drops_them_with_a_warning()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var secretId = await CreateSecretAsync(client, "GitHub token");
        var agent = await CreatedAgentAsync(client, "Coder", WithSecretEnv(new() { ["GITHUB_TOKEN"] = secretId, ["DB_PASSWORD"] = secretId }));

        var zip = await client.GetByteArrayAsync($"/api/agents/{agent.Id}/export", Ct);
        var text = AllText(zip);
        text.ShouldNotContain(TokenValue);
        text.ShouldNotContain(secretId.ToString());
        var package = await AgentPackage.ReadZipAsync(new MemoryStream(zip), Ct);
        package.Manifest.Sandbox!.SecretEnv.ShouldBe(["DB_PASSWORD", "GITHUB_TOKEN"]);

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "agent.zip");
        var response = await client.PostAsync("/api/agents/import", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var imported = (await response.Content.ReadFromJsonAsync<ImportAgentResultDto>(OtomoJson.Options, Ct))!;
        imported.Warnings.ShouldContain(w => w.Contains("DB_PASSWORD, GITHUB_TOKEN") && w.Contains("Sandbox & browser"));
        (await CurrentConfigAsync(app, imported.AgentId)).Sandbox.SecretEnv.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_workspace_package_carries_placeholders_and_resolves_them_by_secret_name()
    {
        byte[] zip;
        await using (var source = Create(new ScriptedModels()))
        {
            var client = await source.AuthenticatedClientAsync();
            await AddConnectionAsync(source);
            var secretId = await CreateSecretAsync(client, "GitHub token");
            var otherId = await CreateSecretAsync(client, "Database", "db-password-0123456789");
            await CreatedAgentAsync(client, "Coder", WithSecretEnv(new() { ["GITHUB_TOKEN"] = secretId, ["DB_PASSWORD"] = otherId }));
            var export = await client.GetAsync("/api/workspace/export", Ct);
            export.StatusCode.ShouldBe(HttpStatusCode.OK);
            zip = await export.Content.ReadAsByteArrayAsync(Ct);
        }
        var text = AllText(zip);
        text.ShouldContain("agent-secret-env.json");
        text.ShouldContain("\"secret\": \"GitHub token\"");
        text.ShouldNotContain(TokenValue);

        await using var app = Create(new ScriptedModels());
        var target = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var here = await CreateSecretAsync(target, "GitHub token", "ghp_otherServerValue0123456789");

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "workspace.zip");
        var response = await target.PostAsync("/api/workspace/import", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var result = (await response.Content.ReadFromJsonAsync<WorkspaceImportResultDto>(OtomoJson.Options, Ct))!;

        result.MissingSecrets.Single(s => s.Name == "Database").UsedBy.ShouldBe([new WorkspaceItemRefDto("agent", "Coder")]);
        result.Items.Single(i => i.Kind == "agent").Messages.ShouldContain(m => m.Contains("DB_PASSWORD") && m.Contains("Database"));
        await using var db = app.CreateDbContext();
        var coder = await db.Agents.AsNoTracking().SingleAsync(a => a.Name == "Coder", Ct);
        (await CurrentConfigAsync(app, coder.Id)).Sandbox.SecretEnv.ShouldBe(new Dictionary<string, Guid> { ["GITHUB_TOKEN"] = here });
    }
}
