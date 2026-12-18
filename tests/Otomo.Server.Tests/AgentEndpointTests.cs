using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>AG-03 and AG-04: agent CRUD, versioning, lifecycle.</summary>
public sealed class AgentEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<(HttpResponseMessage Response, AgentDto Agent)> CreateAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/agents", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (response, (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!);
    }

    private static async Task<HttpResponseMessage> SaveConfigAsync(HttpClient client, Guid id, AgentConfig config, EntityTagHeaderValue? etag, string? note = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{id}/config")
        {
            Content = JsonContent.Create(new { config, changeNote = note }, options: OtomoJson.Options),
        };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<AgentDto> ReadAgentAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Create_makes_version_one_with_a_generated_slug_and_emits_agent_updated()
    {
        var events = new RecordingEventPublisher();
        await using var app = new OtomoAppFactory { ExtraServices = s => s.Replace(ServiceDescriptor.Singleton<IEventPublisher>(events)) };
        using var client = await app.AuthenticatedClientAsync();

        var (response, agent) = await CreateAsync(client, new { name = "Research Assistant", description = "Finds things", config = new AgentConfig { Instructions = "Be brief." } });

        response.Headers.Location!.ToString().ShouldBe($"/api/agents/{agent.Id}");
        response.Headers.ETag.ShouldNotBeNull();
        agent.Slug.ShouldBe("research-assistant");
        agent.CurrentVersion.Number.ShouldBe(1);
        agent.CurrentVersion.Config.Instructions.ShouldBe("Be brief.");
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.Enabled.ShouldBeTrue();
        agent.Requirements.NeedsSandbox.ShouldBeFalse();
        agent.Validation.ShouldHaveSingleItem().Code.ShouldBe("no_model");
        events.Events.ShouldContain(e => e.Type == "agent.updated" && e.Topic == "workspace");

        var (_, second) = await CreateAsync(client, new { name = "Research Assistant" });
        second.Slug.ShouldBe("research-assistant-2");

        var page = await client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct);
        page!.Items.Select(a => a.Name).ShouldBe(["Research Assistant", "Research Assistant"]);
    }

    [Fact]
    public async Task Saving_config_creates_version_n_plus_one_and_requires_a_fresh_etag()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, agent) = await CreateAsync(client, new { name = "Helper" });

        var saved = await SaveConfigAsync(client, agent.Id, new AgentConfig { Instructions = "v2" }, created.Headers.ETag, "Shorter");
        var v2 = await ReadAgentAsync(saved);
        v2.CurrentVersion.Number.ShouldBe(2);
        v2.CurrentVersion.ChangeNote.ShouldBe("Shorter");
        saved.Headers.ETag.ShouldNotBe(created.Headers.ETag);

        var stale = await SaveConfigAsync(client, agent.Id, new AgentConfig { Instructions = "v3" }, created.Headers.ETag);
        await stale.ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var missing = await SaveConfigAsync(client, agent.Id, new AgentConfig(), null);
        await missing.ShouldBeProblemAsync(HttpStatusCode.PreconditionRequired, "if_match_required");

        await using var db = app.CreateDbContext();
        (await db.AgentVersions.CountAsync(v => v.AgentId == agent.Id, Ct)).ShouldBe(2);
        (await db.AgentVersions.SingleAsync(v => v.AgentId == agent.Id && v.Number == 1, Ct)).Config.Instructions.ShouldBe("");
    }

    [Fact]
    public async Task Invalid_config_is_rejected_with_field_errors()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, agent) = await CreateAsync(client, new { name = "Helper" });

        var config = new AgentConfig { Tools = new ToolSettings { EnabledBuiltins = ["shell"] }, SkillIds = [Guid.CreateVersion7()] };
        var problem = await (await SaveConfigAsync(client, agent.Id, config, created.Headers.ETag))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_config");

        problem.Errors!.Keys.ShouldBe(["skillIds[0]", "sandbox.enabled"], ignoreOrder: true);
        problem.Errors["sandbox.enabled"].ShouldHaveSingleItem().ShouldContain("the shell tool");

        var create = await client.PostAsJsonAsync("/api/agents", new { name = "Bad", config }, OtomoJson.Options, Ct);
        await create.ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_config");
    }

    [Fact]
    public async Task Enabling_the_sandbox_creates_the_sandbox_row_and_warns_without_a_provider()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var config = new AgentConfig
        {
            Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet, .. BuiltinToolNames.SandboxSet] },
            Sandbox = new SandboxSettings { Enabled = true, Resources = new SandboxResources { CpuLimit = 1, MemoryMb = 1024 } },
        };

        var (_, agent) = await CreateAsync(client, new { name = "Coder", config });

        agent.SandboxStatus.ShouldBe(SandboxStatus.None);
        agent.Requirements.NeedsSandbox.ShouldBeTrue();
        agent.Validation.Select(v => v.Code).ShouldBe(["no_model", "sandbox_unavailable"], ignoreOrder: true);
        await using var db = app.CreateDbContext();
        var sandbox = await db.Sandboxes.SingleAsync(Ct);
        sandbox.AgentId.ShouldBe(agent.Id);
        sandbox.TemplateId.ShouldBe(WellKnownIds.DefaultSandboxTemplate);
        sandbox.Resources.MemoryMb.ShouldBe(1024);
        sandbox.VolumeName.ShouldBe($"otomo-sbx-{sandbox.Id:N}");
        (await db.Agents.SingleAsync(Ct)).SandboxId.ShouldBe(sandbox.Id);
    }

    [Fact]
    public async Task Slugs_are_validated_and_unique()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, agent) = await CreateAsync(client, new { name = "One", slug = "one" });

        await (await client.PostAsJsonAsync("/api/agents", new { name = "Two", slug = "one" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "slug_taken");
        await (await client.PostAsJsonAsync("/api/agents", new { name = "Two", slug = "Not Valid" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_slug");

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{agent.Id}")
        {
            Content = JsonContent.Create(new { name = "Uno", slug = "uno", description = "First", appearance = new { emoji = "🦄", color = "#AABBCC" } }),
        };
        request.Headers.IfMatch.Add(created.Headers.ETag!);
        var updated = await ReadAgentAsync(await client.SendAsync(request, Ct));
        (updated.Name, updated.Slug, updated.Description, updated.Appearance.Emoji, updated.Appearance.Color).ShouldBe(("Uno", "uno", "First", "🦄", "#aabbcc"));
        updated.CurrentVersion.Number.ShouldBe(1); // metadata is not versioned
    }

    [Fact]
    public async Task Avatar_seed_defaults_to_the_agent_id_and_is_validated()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        // No seed stored: every DTO carries the agent's ID in N format (spec 23 §4.1, D65).
        var (created, agent) = await CreateAsync(client, new { name = "Ada" });
        agent.Appearance.AvatarSeed.ShouldBe(agent.Id.ToString("N"));
        await using (var db = app.CreateDbContext())
        {
            (await db.Agents.SingleAsync(a => a.Id == agent.Id, Ct)).Appearance.AvatarSeed.ShouldBeNull();
        }
        var list = await client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct);
        list!.Items.Single(a => a.Id == agent.Id).Appearance.AvatarSeed.ShouldBe(agent.Id.ToString("N"));
        var read = await client.GetFromJsonAsync<AgentDto>($"/api/agents/{agent.Id}", OtomoJson.Options, Ct);
        read!.Appearance.AvatarSeed.ShouldBe(agent.Id.ToString("N"));

        // A chosen seed and color are stored as given.
        var (_, seeded) = await CreateAsync(client, new { name = "Bea", appearance = new { avatarSeed = "k3x9q2m7pz", color = "#d973e1" } });
        (seeded.Appearance.AvatarSeed, seeded.Appearance.Color).ShouldBe(("k3x9q2m7pz", "#d973e1"));

        // Invalid seeds are refused on create and update.
        foreach (var bad in new[] { "", "with space", "<svg>", new string('x', 65), "ümlaut" })
        {
            await (await client.PostAsJsonAsync("/api/agents", new { name = "Bad", appearance = new { avatarSeed = bad } }, Ct))
                .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_avatar_seed");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{agent.Id}")
        {
            Content = JsonContent.Create(new { name = "Ada", slug = agent.Slug, appearance = new { avatarSeed = "no/slash" } }),
        })
        {
            request.Headers.IfMatch.Add(created.Headers.ETag!);
            await (await client.SendAsync(request, Ct)).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_avatar_seed");
        }

        // Renaming keeps the face; an update without a seed (an older client) keeps the stored one.
        var etag = created.Headers.ETag!;
        foreach (var body in new object[]
        {
            new { name = "Ada", slug = agent.Slug, appearance = new { avatarSeed = "ada.1", color = "#e3508e" } },
            new { name = "Ada Lovelace", slug = "ada-lovelace", appearance = new { emoji = "🦄", color = "#e3508e" } },
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/agents/{agent.Id}") { Content = JsonContent.Create(body) };
            request.Headers.IfMatch.Add(etag);
            var response = await client.SendAsync(request, Ct);
            (await ReadAgentAsync(response)).Appearance.AvatarSeed.ShouldBe("ada.1");
            etag = response.Headers.ETag!;
        }
    }

    [Fact]
    public async Task Versions_can_be_listed_read_and_restored()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, agent) = await CreateAsync(client, new { name = "Helper", config = new AgentConfig { Instructions = "first" } });
        await ReadAgentAsync(await SaveConfigAsync(client, agent.Id, new AgentConfig { Instructions = "second" }, created.Headers.ETag));

        var restored = await ReadAgentAsync(await client.PostAsync($"/api/agents/{agent.Id}/versions/1/restore", null, Ct));
        restored.CurrentVersion.Number.ShouldBe(3);
        restored.CurrentVersion.Config.Instructions.ShouldBe("first");
        restored.CurrentVersion.ChangeNote.ShouldBe("Restored version 1");

        var versions = await client.GetFromJsonAsync<List<AgentVersionSummaryDto>>($"/api/agents/{agent.Id}/versions", OtomoJson.Options, Ct);
        versions!.Select(v => (v.Number, v.IsCurrent)).ShouldBe([(3, true), (2, false), (1, false)]);
        var v2 = await client.GetFromJsonAsync<AgentVersionConfigDto>($"/api/agents/{agent.Id}/versions/2", OtomoJson.Options, Ct);
        v2!.Config.Instructions.ShouldBe("second");
        await (await client.GetAsync($"/api/agents/{agent.Id}/versions/9", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_version_not_found");
    }

    [Fact]
    public async Task Duplicate_copies_the_config_but_not_threads()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, agent) = await CreateAsync(client, new { name = "Helper", appearance = new { emoji = "🐙", color = "#123456" }, config = new AgentConfig { Instructions = "copy me" } });
        await using (var db = app.CreateDbContext())
        {
            db.Threads.Add(new AgentThread { AgentId = agent.Id, Title = "Old chat" });
            await db.SaveChangesAsync(Ct);
        }

        var response = await client.PostAsJsonAsync($"/api/agents/{agent.Id}/duplicate", new { name = "Helper copy" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var copy = (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!;

        copy.Id.ShouldNotBe(agent.Id);
        (copy.Name, copy.Slug, copy.Appearance.Emoji).ShouldBe(("Helper copy", "helper-copy", "🐙"));
        copy.CurrentVersion.Config.Instructions.ShouldBe("copy me");
        copy.CurrentVersion.ChangeNote.ShouldBe("Duplicated from Helper");
        await using var check = app.CreateDbContext();
        (await check.Threads.CountAsync(t => t.AgentId == copy.Id, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Disable_archive_and_delete_follow_the_lifecycle()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, agent) = await CreateAsync(client, new { name = "Helper" });
        await using (var db = app.CreateDbContext())
        {
            db.Threads.Add(new AgentThread { AgentId = agent.Id, Title = "Chat" });
            await db.SaveChangesAsync(Ct);
        }

        (await client.PutAsJsonAsync($"/api/agents/{agent.Id}/enabled", new { enabled = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ReadAgentAsync(await client.GetAsync($"/api/agents/{agent.Id}", Ct))).Status.ShouldBe(AgentStatus.Disabled);

        await (await client.DeleteAsync($"/api/agents/{agent.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "agent_not_archived");

        (await client.PostAsync($"/api/agents/{agent.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
        (await client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents?archived=true", OtomoJson.Options, Ct))!.Items.ShouldHaveSingleItem();
        (await client.PostAsync($"/api/agents/{agent.Id}/unarchive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct))!.Items.ShouldHaveSingleItem();

        (await client.PostAsync($"/api/agents/{agent.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/agents/{agent.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await (await client.GetAsync($"/api/agents/{agent.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_not_found");
        await using var check = app.CreateDbContext();
        (await check.Threads.CountAsync(Ct)).ShouldBe(0);
        (await check.AgentVersions.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task An_agent_in_another_agents_delegation_list_cannot_be_deleted()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, target) = await CreateAsync(client, new { name = "Worker" });
        await CreateAsync(client, new
        {
            name = "Lead",
            config = new AgentConfig { Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = [target.Id] } },
        });
        (await client.PostAsync($"/api/agents/{target.Id}/archive", null, Ct)).EnsureSuccessStatusCode();

        var problem = await (await client.DeleteAsync($"/api/agents/{target.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        problem.Detail.ShouldNotBeNull().ShouldContain("Lead");
    }

    [Fact]
    public async Task Validate_config_reports_errors_and_warnings_without_saving()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync("/api/agents/validate-config",
            new AgentConfig { Browser = new BrowserSettings { Mode = BrowserMode.Headless } }, OtomoJson.Options, Ct);

        var result = (await response.Content.ReadFromJsonAsync<AgentValidationResult>(OtomoJson.Options, Ct))!;
        result.Errors.ShouldHaveSingleItem().Code.ShouldBe("sandbox_required");
        result.Warnings.ShouldHaveSingleItem().Code.ShouldBe("no_model");
        result.Requirements.SandboxReasons.ShouldBe(["the headless browser"]);
    }

    [Fact]
    public async Task Agent_endpoints_need_authentication()
    {
        await using var app = new OtomoAppFactory();
        using (await app.AuthenticatedClientAsync()) { }
        using var anonymous = app.CreateWebClient();

        (await anonymous.GetAsync("/api/agents", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/agent-templates", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}

internal sealed class RecordingEventPublisher : IEventPublisher
{
    public List<(string Topic, string Type, object Data)> Events { get; } = [];

    public ValueTask PublishAsync(string topic, string type, object data, CancellationToken ct)
    {
        lock (Events)
        {
            Events.Add((topic, type, data));
        }
        return ValueTask.CompletedTask;
    }
}
