using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Agents;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>AG-05 and AG-06: agent packages and built-in templates.</summary>
public sealed class AgentPackageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixtureDir(string name) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "agent-packages", name);

    private static byte[] ZipFolder(string folder, string root)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var path = $"{root}/{Path.GetRelativePath(folder, file).Replace('\\', '/')}";
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(File.ReadAllBytes(file));
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, byte[] zip)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "agent.zip");
        return await client.PostAsync("/api/agents/import", form, Ct);
    }

    private static async Task<ImportAgentResultDto> ImportOkAsync(HttpClient client, byte[] zip)
    {
        var response = await ImportAsync(client, zip);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ImportAgentResultDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<AgentDto> GetAgentAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<AgentDto>($"/api/agents/{id}", OtomoJson.Options, Ct))!;

    private static async Task<Guid> AddMockConnectionAsync(HttpClient client, MockOpenAIServer mock)
    {
        var response = await client.PostAsJsonAsync("/api/providers", new { name = "Mock", kind = "OpenAICompatible", baseUrl = mock.BaseUrl.ToString() }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ProviderConnectionDto>(OtomoJson.Options, Ct))!.Id;
    }

    [Fact]
    public async Task Golden_package_imports_with_names_resolved_and_warnings_for_missing_items()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var connectionId = await AddMockConnectionAsync(client, mock);

        var result = await ImportOkAsync(client, ZipFolder(FixtureDir("research"), "research"));

        var agent = await GetAgentAsync(client, result.AgentId);
        (agent.Name, agent.Slug, agent.Description, agent.Appearance.Emoji, agent.Appearance.Color)
            .ShouldBe(("Research Assistant", "research", "Researches topics on the web and writes reports.", "🔎", "#4f46e5"));
        var config = agent.CurrentVersion.Config;
        config.Instructions.ShouldBe("You research topics for {{company}} and write sourced reports.\n");
        config.Model.Primary.ShouldBe(new ModelRef(connectionId, "mock-chat"));
        config.Model.Fallbacks.ShouldBeEmpty();
        config.Model.ReasoningEffort.ShouldBe(ReasoningEffort.Medium);
        config.Tools.EnabledBuiltins.ShouldBe(["shell", "read_file", "write_file", "web_fetch", "publish_artifact"]);
        config.Tools.Overrides["shell"].ShouldBe(ToolApprovalOverride.AlwaysAsk);
        // The embedded skill is imported (spec 12) and attached.
        var skill = (await client.GetFromJsonAsync<List<SkillSummaryDto>>("/api/skills", OtomoJson.Options, Ct))!.Where(s => s.Source != SkillSource.BuiltIn).ShouldHaveSingleItem();
        (skill.Name, skill.Source).ShouldBe(("pdf-report", SkillSource.Uploaded));
        config.SkillIds.ShouldBe([skill.Id]);
        config.McpServers.ShouldBeEmpty();
        config.OutputTypeId.ShouldBeNull();
        config.Sandbox.Enabled.ShouldBeTrue();
        config.Sandbox.TemplateId.ShouldBeNull();
        config.Browser.Mode.ShouldBe(BrowserMode.Headless);
        config.Approval.Allow.ShouldBe(["read_file", "web_fetch"]);
        config.Variables.ShouldBe(new Dictionary<string, string> { ["company"] = "ACME" });
        config.Limits.MaxSteps.ShouldBe(50);

        result.Warnings.ShouldContain(w => w.Contains("Anthropic") && w.Contains("claude-sonnet-5-5"));
        result.Warnings.ShouldContain(w => w.Contains("Skill 'pdf-report' was imported"));
        result.Warnings.ShouldContain(w => w.Contains("MCP server 'github'"));
        result.Warnings.ShouldContain(w => w.Contains("Output type 'research-report'"));
        result.Warnings.ShouldContain(w => w.Contains("Sandbox template 'research-tools'"));
        result.Warnings.ShouldContain(w => w.Contains("no sandbox provider"));

        // Importing again keeps the old agent and suffixes the slug; the existing skill is reused.
        var again = await ImportOkAsync(client, ZipFolder(FixtureDir("research"), "research"));
        var second = await GetAgentAsync(client, again.AgentId);
        second.Slug.ShouldBe("research-2");
        second.CurrentVersion.Config.SkillIds.ShouldBe([skill.Id]);
        again.Warnings.ShouldContain(w => w.Contains("Skill 'pdf-report' already exists here"));
    }

    [Fact]
    public async Task Export_then_import_on_a_fresh_server_reproduces_the_config()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        var source = new AgentConfig
        {
            Instructions = "Help {{team}}.",
            Variables = new() { ["team"] = "ops" },
            Model = new ModelSelection { Temperature = 0.2, MaxOutputTokens = 2048, ReasoningEffort = ReasoningEffort.Low },
            Tools = new ToolSettings { EnabledBuiltins = ["ask_user", "web_fetch"], Overrides = new() { ["web_fetch"] = ToolApprovalOverride.NeverAsk } },
            Knowledge = new KnowledgeSettings { AutoRetrieve = true, AutoRetrieveTopK = 7 },
            Approval = new ApprovalPolicy { Mode = ApprovalMode.Never, Block = ["web_fetch(*.internal)"], TimeoutMinutes = 15 },
            Context = new ContextSettings { CompactAtPercent = 60, KeepRecentTurns = 3, MaxToolResultChars = 5000 },
            Limits = new RunLimits { MaxSteps = 12, MaxDurationMinutes = 20, MaxCostUsd = 1.25m },
            Delegation = new DelegationSettings { Enabled = true, MaxDepth = 1 },
        };

        byte[] zip;
        string sourceJson;
        await using (var first = new OtomoAppFactory())
        {
            using var client = await first.AuthenticatedClientAsync();
            var connection = await AddMockConnectionAsync(client, mock);
            source = source with { Model = source.Model with { Primary = new ModelRef(connection, "mock-chat"), Fallbacks = [new ModelRef(connection, "mock-embed")] } };
            var (_, agent) = await AgentEndpointTests.CreateAsync(client, new
            {
                name = "Ops helper",
                description = "Runbooks",
                appearance = new { avatarSeed = "ops.helper-7", color = "#62e9da" },
                config = source,
            });
            sourceJson = Normalize(agent.CurrentVersion.Config);

            var response = await client.GetAsync($"/api/agents/{agent.Id}/export", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
            response.Content.Headers.ContentDisposition!.FileName.ShouldNotBeNull().ShouldContain("ops-helper.zip");
            zip = await response.Content.ReadAsByteArrayAsync(Ct);
        }

        using (var archive = new ZipArchive(new MemoryStream(zip)))
        {
            archive.Entries.Select(e => e.FullName).ShouldBe(["ops-helper/agent.yaml", "ops-helper/instructions.md"], ignoreOrder: true);
            using var reader = new StreamReader(archive.GetEntry("ops-helper/agent.yaml")!.Open());
            var yaml = await reader.ReadToEndAsync(Ct);
            yaml.ShouldContain("schema: otomo.agent/v1");
            yaml.ShouldContain("providerKind: OpenAICompatible");
            yaml.ShouldNotContain("connectionId", Case.Insensitive);
            // The face travels with the package (spec 23 §4.1); the emoji is no longer written.
            yaml.ShouldContain("avatarSeed: ops.helper-7");
            yaml.ShouldNotContain("emoji");
        }

        await using var second = new OtomoAppFactory();
        using var target = await second.AuthenticatedClientAsync();
        var targetConnection = await AddMockConnectionAsync(target, mock);
        var result = await ImportOkAsync(target, zip);

        result.Warnings.ShouldBe(["The model mock-chat may not support tool calling; tools may not work."]); // nothing went missing on the way
        var imported = await GetAgentAsync(target, result.AgentId);
        (imported.Name, imported.Slug, imported.Description).ShouldBe(("Ops helper", "ops-helper", "Runbooks"));
        (imported.Appearance.AvatarSeed, imported.Appearance.Color).ShouldBe(("ops.helper-7", "#62e9da"));
        imported.CurrentVersion.Config.Model.Primary!.ConnectionId.ShouldBe(targetConnection);
        Normalize(imported.CurrentVersion.Config).ShouldBe(sourceJson);
    }

    /// <summary>The config as JSON with connection IDs blanked, since they differ between servers.</summary>
    private static string Normalize(AgentConfig config)
    {
        static ModelRef? Strip(ModelRef? m) => m is null ? null : m with { ConnectionId = Guid.Empty };
        var stripped = config with
        {
            Model = config.Model with { Primary = Strip(config.Model.Primary), Fallbacks = [.. config.Model.Fallbacks.Select(m => Strip(m)!)] },
            Approval = config.Approval with { AutoApproverModel = Strip(config.Approval.AutoApproverModel) },
        };
        return System.Text.Json.JsonSerializer.Serialize(stripped, OtomoJson.Options);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("agent/../../evil.txt")]
    [InlineData("C:/evil.txt")]
    public async Task Zip_slip_entries_are_rejected(string path)
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var zip = Zip(("agent/agent.yaml", "schema: otomo.agent/v1\nname: X\n"), (path, "boom"));

        await (await ImportAsync(client, zip)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");
        await using var db = app.CreateDbContext();
        (await db.Agents.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Broken_packages_are_rejected_with_clear_codes()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        await (await ImportAsync(client, Encoding.UTF8.GetBytes("not a zip"))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");
        await (await ImportAsync(client, Zip(("readme.md", "hi")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");
        await (await ImportAsync(client, Zip(("agent.yaml", "schema: otomo.agent/v9\nname: X\n")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "unsupported_package_schema");
        await (await ImportAsync(client, Zip(("agent.yaml", "name: [unclosed")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");
        await (await ImportAsync(client, Zip(("agent.yaml", "name: !custom-tag X\n")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_package");
        // A package whose own settings contradict each other fails validation.
        await (await ImportAsync(client, Zip(("agent.yaml", "name: X\ntools: { enabledBuiltins: [shell] }\nsandbox: { enabled: false }\n"))))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_config");
    }

    [Fact]
    public async Task Older_packages_keep_their_emoji_and_invalid_seeds_give_the_agent_its_own_face()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var old = await ImportOkAsync(client, Zip(
            ("old/agent.yaml", "schema: otomo.agent/v1\nname: Old timer\nappearance: { emoji: \"🦉\", color: \"#123456\" }\n"),
            ("old/instructions.md", "Hi.")));
        var oldAgent = await GetAgentAsync(client, old.AgentId);
        (oldAgent.Appearance.Emoji, oldAgent.Appearance.Color, oldAgent.Appearance.AvatarSeed)
            .ShouldBe(("🦉", "#123456", old.AgentId.ToString("N")));

        var bad = await ImportOkAsync(client, Zip(
            ("bad/agent.yaml", "schema: otomo.agent/v1\nname: Bad seed\nappearance: { avatarSeed: \"not a seed!\" }\n"),
            ("bad/instructions.md", "Hi.")));
        bad.Warnings.ShouldContain("The package's avatar seed is not valid; the agent gets a face of its own.");
        (await GetAgentAsync(client, bad.AgentId)).Appearance.AvatarSeed.ShouldBe(bad.AgentId.ToString("N"));
    }

    [Fact]
    public async Task Templates_are_listed_with_their_requirements()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var templates = (await client.GetFromJsonAsync<List<AgentTemplateDto>>("/api/agent-templates", OtomoJson.Options, Ct))!;

        templates.Select(t => t.Key).ShouldBe(["assistant", "researcher", "coder", "analyst", "writer", "claude-code"]);
        templates.Single(t => t.Key == "assistant").Requirements.NeedsSandbox.ShouldBeFalse();
        templates.Single(t => t.Key == "researcher").Requirements.SandboxReasons.ShouldContain("the headless browser");
        templates.Single(t => t.Key == "claude-code").Requirements.SandboxReasons.ShouldBe(["the external CLI harness"]);
        templates.ShouldAllBe(t => t.Name.Length > 0 && t.Description.Length > 0);
        // Every template has a fixed face of its own (spec 23 §4.1).
        templates.ShouldAllBe(t => AgentService.IsValidAvatarSeed(t.Appearance.AvatarSeed));
        templates.Select(t => t.Appearance.AvatarSeed).Distinct().Count().ShouldBe(templates.Count);
    }

    [Fact]
    public async Task All_six_templates_import_cleanly_on_a_fresh_server()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Testing:EnableFakeProvider"] = "true" });
        using var client = await app.AuthenticatedClientAsync();
        var fake = await client.PostAsJsonAsync("/api/providers", new { name = "Scripted", kind = "Fake" }, Ct);
        fake.StatusCode.ShouldBe(HttpStatusCode.Created, await fake.Content.ReadAsStringAsync(Ct));
        var connectionId = (await fake.Content.ReadFromJsonAsync<ProviderConnectionDto>(OtomoJson.Options, Ct))!.Id;
        await using (var db = app.CreateDbContext())
        {
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { DefaultModel = new ModelRef(connectionId, "echo") };
            await db.SaveChangesAsync(Ct);
        }

        foreach (var key in AgentTemplates.Keys)
        {
            var (_, agent) = await AgentEndpointTests.CreateAsync(client, new { name = $"My {key}", templateKey = key });

            agent.SourceTemplateKey.ShouldBe(key);
            agent.Appearance.AvatarSeed.ShouldBe(AgentTemplates.List().Single(t => t.Key == key).Appearance.AvatarSeed);
            agent.Slug.ShouldBe($"my-{key}");
            agent.CurrentVersion.Number.ShouldBe(1);
            agent.CurrentVersion.ChangeNote.ShouldBe($"Created from template {key}");
            agent.CurrentVersion.Config.Instructions.ShouldNotBeNullOrWhiteSpace();
            // Only features this test server lacks may be reported: output types (spec 14) and the sandbox provider.
            agent.Validation.ShouldAllBe(v => v.Code == "sandbox_unavailable", key);
        }

        await using var check = app.CreateDbContext();
        var agents = await check.Agents.ToListAsync(Ct);
        agents.Count.ShouldBe(6);
        agents.Single(a => a.SourceTemplateKey == "claude-code").HarnessKind.ShouldBe(HarnessKind.ExternalCli);
        agents.Single(a => a.SourceTemplateKey == "assistant").SandboxId.ShouldBeNull();
        (await check.Sandboxes.CountAsync(Ct)).ShouldBe(5);
    }

    [Fact]
    public async Task Unknown_template_is_not_found()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        await (await client.PostAsJsonAsync("/api/agents", new { name = "X", templateKey = "nope" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "template_not_found");
    }
}
