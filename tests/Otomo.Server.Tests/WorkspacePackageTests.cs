using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Endpoints;
using Otomo.Server.Workspaces;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 20 ST-09: the workspace package. Export on one server and import on a fresh one recreates the configuration;
/// secret values and webhook tokens never travel; missing secrets are listed; a dry run changes nothing; import is
/// idempotent by name and updates only with <c>overwrite</c>.
/// </summary>
public sealed class WorkspacePackageTests
{
    private const string SharedValue = "sk-shared-value-0123456789";
    private const string HeaderValue = "key-abcdefghijkl";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<T> CreatedAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    private static async Task<WorkspaceImportResultDto> ImportAsync(HttpClient client, byte[] zip, string query = "")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "workspace.zip");
        var response = await client.PostAsync($"/api/workspace/import{query}", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<WorkspaceImportResultDto>(OtomoJson.Options, Ct))!;
    }

    private static string Describe(WorkspaceImportResultDto result) =>
        string.Join("\n", result.Items.Select(i => $"{i.Kind} {i.Name}: {i.Action} {string.Join(" | ", i.Messages)}"));

    /// <summary>Every file of the zip, nested zips included, as text.</summary>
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

    /// <summary>A source workspace with an item of every kind; returns the exported package and the webhook token.</summary>
    private static async Task<(byte[] Zip, string WebhookToken)> ExportSourceAsync()
    {
        await using var app = Create(new ScriptedModels());
        var (client, helperId) = await SetUpAsync(app, name: "Helper");

        var skill = await client.PostAsJsonAsync("/api/skills", new { name = "notes", description = "Take notes. Use when asked for notes.", body = "# Notes\n" }, OtomoJson.Options, Ct);
        var skillId = (await CreatedAsync<JsonElement>(skill)).GetProperty("id").GetGuid();
        var brief = await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/output-types", new { name = "Brief", kind = "Markdown", contract = "Three bullets." }, OtomoJson.Options, Ct));
        var shared = await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/secrets", new { name = "Shared key", value = SharedValue, kind = "ApiKey" }, OtomoJson.Options, Ct));
        await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/sandbox-templates", new
        {
            name = "Keyed",
            envVars = new Dictionary<string, string> { ["MODE"] = "test" },
            secretEnvVars = new Dictionary<string, object> { ["API_KEY"] = new { secretId = shared.GetProperty("id").GetGuid() } },
        }, OtomoJson.Options, Ct));
        var mcp = await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/mcp-servers", new
        {
            name = "remote",
            transport = "Http",
            url = "http://127.0.0.1:9/mcp",
            secretHeaders = new Dictionary<string, object> { ["X-Api-Key"] = new { value = HeaderValue } },
        }, OtomoJson.Options, Ct));

        var researcherId = await CreateAgentAsync(client, new AgentConfig
        {
            Instructions = "Research carefully.",
            SkillIds = [skillId],
            OutputTypeId = brief.GetProperty("id").GetGuid(),
            McpServers = [new McpBinding(mcp.GetProperty("id").GetGuid(), null)],
            Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [helperId] },
        }, name: "Researcher");

        var job = await CreatedAsync<JobDto>(await client.PostAsJsonAsync("/api/jobs", new { agentId = researcherId, name = "Daily", promptTemplate = "Report on {{date}}." }, OtomoJson.Options, Ct));
        await CreatedAsync<JobTriggerDto>(await client.PostAsJsonAsync($"/api/jobs/{job.Id}/triggers", new { kind = "Cron", cronExpression = "0 9 * * *", timeZone = "UTC" }, OtomoJson.Options, Ct));
        var webhook = await CreatedAsync<JobTriggerDto>(await client.PostAsJsonAsync($"/api/jobs/{job.Id}/triggers", new { kind = "Webhook" }, OtomoJson.Options, Ct));
        var token = webhook.WebhookUrl!.Split('/', '?', '=').Last(p => p.Length >= 20);

        await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/slash-commands", new { name = "summarize", promptTemplate = "Summarize: {{input}}", agentId = researcherId }, OtomoJson.Options, Ct));
        var layout = new
        {
            version = 2,
            rail = new { agentIds = new[] { researcherId }, expanded = true, shortcuts = new[] { "inbox", "jobs" } },
            home = new
            {
                widgets = new object[]
                {
                    new { id = "w1", type = "quickPrompt", size = "md", options = new { agentId = researcherId } },
                    new { id = "w2", type = "jobStatus", size = "sm", options = new { jobId = job.Id } },
                },
            },
        };
        (await PreferenceTests.PutAsync(client, "layout", layout, "\"0\"")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var export = await client.GetAsync("/api/workspace/export", Ct);
        export.StatusCode.ShouldBe(HttpStatusCode.OK, await export.Content.ReadAsStringAsync(Ct));
        export.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        return (await export.Content.ReadAsByteArrayAsync(Ct), token);
    }

    [Fact]
    public async Task Export_and_import_recreate_the_configuration_without_secrets()
    {
        var (zip, webhookToken) = await ExportSourceAsync();

        // No secret values or webhook tokens; secret references are names.
        var text = AllText(zip);
        text.ShouldNotContain(SharedValue);
        text.ShouldNotContain(HeaderValue);
        text.ShouldNotContain(webhookToken);
        text.ShouldContain("\"secret\": \"Shared key\"");
        text.ShouldContain("agents/helper.zip");
        text.ShouldContain("skills/notes.zip");

        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);

        // A dry run lists what would happen and changes nothing.
        var dry = await ImportAsync(client, zip, "?dryRun=true");
        dry.DryRun.ShouldBeTrue();
        dry.Items.ShouldAllBe(i => i.Action == WorkspaceImportAction.Create, Describe(dry));
        dry.Items.Select(i => i.Kind).Distinct().Order().ShouldBe(
            ["agent", "job", "mcpServer", "outputType", "preference", "sandboxTemplate", "skill", "slashCommand"]);
        dry.MissingSecrets.Single(s => s.Name == "Shared key").UsedBy.ShouldBe([new WorkspaceItemRefDto("sandboxTemplate", "Keyed")]);
        dry.MissingSecrets.ShouldContain(s => s.UsedBy.Contains(new WorkspaceItemRefDto("mcpServer", "remote")));
        await using (var db = app.CreateDbContext())
        {
            (await db.Agents.CountAsync(Ct)).ShouldBe(0);
            (await db.Skills.CountAsync(s => s.Source != SkillSource.BuiltIn, Ct)).ShouldBe(0);
            (await db.OutputTypes.CountAsync(o => !o.IsBuiltIn, Ct)).ShouldBe(0);
            (await db.SandboxTemplates.CountAsync(t => !t.IsBuiltIn, Ct)).ShouldBe(0);
            (await db.McpServers.CountAsync(Ct)).ShouldBe(0);
            (await db.Jobs.CountAsync(Ct)).ShouldBe(0);
            (await db.SlashCommands.CountAsync(Ct)).ShouldBe(0);
            (await db.UserPreferences.CountAsync(Ct)).ShouldBe(0);
        }

        // The import creates everything; what needs a missing secret comes without it.
        var imported = await ImportAsync(client, zip);
        imported.Items.ShouldAllBe(i => i.Action == WorkspaceImportAction.Create, Describe(imported));
        imported.MissingSecrets.Select(s => s.Name).ShouldBe(dry.MissingSecrets.Select(s => s.Name));
        await using (var db = app.CreateDbContext())
        {
            var agents = await db.Agents.AsNoTracking().ToDictionaryAsync(a => a.Name, Ct);
            agents.Keys.Order().ShouldBe(["Helper", "Researcher"]);
            var researcher = agents["Researcher"];
            var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == researcher.CurrentVersionId).Select(v => v.Config).SingleAsync(Ct);
            config.Instructions.ShouldBe("Research carefully.");
            config.Model.Primary.ShouldBe(new ModelRef(ConnectionId, ModelId));
            var skill = await db.Skills.AsNoTracking().SingleAsync(s => s.Name == "notes", Ct);
            config.SkillIds.ShouldBe([skill.Id]);
            var output = await db.OutputTypes.AsNoTracking().SingleAsync(o => o.Name == "Brief", Ct);
            (config.OutputTypeId, output.Contract).ShouldBe((output.Id, "Three bullets."));
            var server = await db.McpServers.AsNoTracking().SingleAsync(s => s.Name == "remote", Ct);
            config.McpServers.Select(m => m.McpServerId).ShouldBe([server.Id]);
            (server.Enabled, server.SecretHeaders.Count).ShouldBe((false, 0));
            config.Delegation.AllowedAgentIds.ShouldBe([agents["Helper"].Id]);

            var template = await db.SandboxTemplates.AsNoTracking().SingleAsync(t => t.Name == "Keyed", Ct);
            (template.EnvVars["MODE"], template.SecretEnvVars.Count).ShouldBe(("test", 0));

            var job = await db.Jobs.AsNoTracking().SingleAsync(Ct);
            (job.Name, job.AgentId, job.PromptTemplate).ShouldBe(("Daily", researcher.Id, "Report on {{date}}."));
            var triggers = await db.JobTriggers.AsNoTracking().Where(t => t.JobId == job.Id).ToListAsync(Ct);
            triggers.Select(t => t.Kind).Order().ShouldBe([JobTriggerKind.Cron, JobTriggerKind.Webhook]);
            triggers.Single(t => t.Kind == JobTriggerKind.Cron).CronExpression.ShouldBe("0 9 * * *");

            var command = await db.SlashCommands.AsNoTracking().SingleAsync(Ct);
            (command.Name, command.AgentId).ShouldBe(("summarize", researcher.Id));

            // IDs in the layout point at the new agent and job; the rail's order is mapped too (spec 23 §4.5).
            var (layout, _) = await PreferenceTests.GetAsync(client, "layout");
            layout.Value.GetProperty("rail").GetProperty("agentIds")[0].GetGuid().ShouldBe(researcher.Id);
            layout.Value.GetProperty("rail").GetProperty("expanded").GetBoolean().ShouldBeTrue();
            var widgets = layout.Value.GetProperty("home").GetProperty("widgets");
            widgets[0].GetProperty("options").GetProperty("agentId").GetGuid().ShouldBe(researcher.Id);
            widgets[1].GetProperty("options").GetProperty("jobId").GetGuid().ShouldBe(job.Id);
        }

        // Importing again skips everything that exists by name.
        var again = await ImportAsync(client, zip);
        again.Items.ShouldAllBe(i => i.Action == WorkspaceImportAction.Skip, Describe(again));
        await using (var db = app.CreateDbContext())
        {
            (await db.Agents.CountAsync(Ct)).ShouldBe(2);
            (await db.Jobs.CountAsync(Ct)).ShouldBe(1);
            (await db.McpServers.CountAsync(Ct)).ShouldBe(1);
        }

        // Once the missing secret exists, an overwrite import fills it in and keeps the webhook's token.
        await CreatedAsync<JsonElement>(await client.PostAsJsonAsync("/api/secrets", new { name = "Shared key", value = "sk-new-value-on-target", kind = "ApiKey" }, OtomoJson.Options, Ct));
        Guid webhookId;
        await using (var db = app.CreateDbContext())
        {
            webhookId = (await db.JobTriggers.AsNoTracking().SingleAsync(t => t.Kind == JobTriggerKind.Webhook, Ct)).Id;
        }
        var overwritten = await ImportAsync(client, zip, "?overwrite=true");
        overwritten.Items.ShouldAllBe(i => i.Action == WorkspaceImportAction.Update, Describe(overwritten));
        overwritten.MissingSecrets.ShouldNotContain(s => s.Name == "Shared key");
        await using (var db = app.CreateDbContext())
        {
            var shared = await db.Secrets.AsNoTracking().SingleAsync(s => s.Name == "Shared key", Ct);
            (await db.SandboxTemplates.AsNoTracking().SingleAsync(t => t.Name == "Keyed", Ct)).SecretEnvVars["API_KEY"].ShouldBe(shared.Id);
            (await db.Agents.CountAsync(Ct)).ShouldBe(2);
            var triggers = await db.JobTriggers.AsNoTracking().ToListAsync(Ct);
            triggers.Count.ShouldBe(2);
            triggers.Single(t => t.Kind == JobTriggerKind.Webhook).Id.ShouldBe(webhookId);
        }
    }

    [Fact]
    public async Task Broken_packages_are_rejected_and_bad_items_are_reported_without_stopping_the_import()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);

        using var notZip = new MultipartFormDataContent { { new ByteArrayContent("nope"u8.ToArray()), "package", "x.zip" } };
        await (await client.PostAsync("/api/workspace/import", notZip, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");

        var package = new WorkspacePackage { Manifest = new WorkspaceManifest(WorkspaceManifest.SchemaV1, DateTimeOffset.UnixEpoch, "0.1.0", "Elsewhere") };
        package.SlashCommands.Add(new SlashCommandPackage("new", null, "Clashes with a built-in.", null, true));
        package.SlashCommands.Add(new SlashCommandPackage("standup", null, "Write my standup.", null, true));
        package.Jobs.Add(new JobPackage("Orphan", "missing-agent", null, "Hi", JobThreadPolicy.NewThreadPerRun, null, JobConcurrencyPolicy.Skip, 1, 60, true, []));
        var result = await ImportAsync(client, package.ToZip());
        result.Items.Select(i => (i.Kind, i.Name, i.Action)).ShouldBe([
            ("job", "Orphan", WorkspaceImportAction.Error),
            ("slashCommand", "new", WorkspaceImportAction.Error),
            ("slashCommand", "standup", WorkspaceImportAction.Create),
        ]);
        await using var db = app.CreateDbContext();
        (await db.SlashCommands.AsNoTracking().Select(c => c.Name).ToListAsync(Ct)).ShouldBe(["standup"]);
    }
}
