using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Sandbox;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>SB-09: sandbox template endpoints, revisions, secrets, the built-in template and setup reruns.</summary>
public sealed class SandboxTemplateEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(SandboxTemplateDto Dto, EntityTagHeaderValue ETag)> GetAsync(HttpClient client, Guid id)
    {
        var response = await client.GetAsync($"/api/sandbox-templates/{id}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!, response.Headers.ETag!);
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, object body, EntityTagHeaderValue? etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/sandbox-templates/{id}") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task An_empty_base_image_setting_keeps_the_default_image()
    {
        // `OTOMO__SANDBOX__BASEIMAGE: ${OTOMO_SANDBOX_IMAGE:-}` in deploy/docker-compose.yml gives "" when unset (spec 22 DP-04).
        await using var app = SandboxTestApp.Create(new() { ["Otomo:Sandbox:BaseImage"] = "" });
        using var client = await app.AuthenticatedClientAsync();
        var list = await client.GetFromJsonAsync<List<SandboxTemplateDto>>("/api/sandbox-templates", OtomoJson.Options, Ct);
        list!.ShouldHaveSingleItem().BaseImage.ShouldBe(SandboxOptions.DefaultBaseImage);
    }

    [Fact]
    public async Task The_built_in_default_template_is_seeded_read_only_and_can_be_copied()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();

        var list = await client.GetFromJsonAsync<List<SandboxTemplateDto>>("/api/sandbox-templates", OtomoJson.Options, Ct);
        var builtIn = list!.ShouldHaveSingleItem();
        builtIn.Id.ShouldBe(WellKnownIds.DefaultSandboxTemplate);
        builtIn.Name.ShouldBe("default");
        builtIn.IsBuiltIn.ShouldBeTrue();
        builtIn.BaseImage.ShouldBe(SandboxOptions.DevBaseImage);
        builtIn.ImageTag.ShouldBe(SandboxOptions.DevBaseImage);
        builtIn.Revision.Length.ShouldBe(64);

        var (_, etag) = await GetAsync(client, builtIn.Id);
        await (await PutAsync(client, builtIn.Id, new { name = "mine" }, etag)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "template_read_only");
        using (var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/sandbox-templates/{builtIn.Id}"))
        {
            delete.Headers.IfMatch.Add(etag);
            await (await client.SendAsync(delete, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "template_read_only");
        }

        var copied = await client.PostAsync($"/api/sandbox-templates/{builtIn.Id}/copy", null, Ct);
        copied.StatusCode.ShouldBe(HttpStatusCode.Created);
        var copy = (await copied.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!;
        copy.Name.ShouldBe("default (copy)");
        copy.IsBuiltIn.ShouldBeFalse();
        copy.Revision.ShouldBe(builtIn.Revision);
    }

    [Fact]
    public async Task The_built_in_template_follows_the_configured_base_image()
    {
        await using var app = SandboxTestApp.Create(new() { ["Otomo:Sandbox:BaseImage"] = "ghcr.io/example/otomo-sandbox-full:1.2.3" });
        using var client = await app.AuthenticatedClientAsync();

        var (dto, _) = await GetAsync(client, WellKnownIds.DefaultSandboxTemplate);
        dto.BaseImage.ShouldBe("ghcr.io/example/otomo-sandbox-full:1.2.3");
    }

    [Fact]
    public async Task Crud_uses_etags_and_the_revision_changes_with_content_only()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();

        var created = await SandboxTestApp.CreateTemplateAsync(client, new
        {
            name = "Rust",
            description = "Rust toolchain",
            baseImage = "otomo-sandbox-base:dev",
            dockerfileFragment = "RUN apt-get update && apt-get install -y rustc",
            setupScript = "cargo --version",
            envVars = new Dictionary<string, string> { ["RUST_LOG"] = "info" },
        });
        created.ImageTag.ShouldBe(SandboxNames.TemplateImage(created.Id, created.Revision));
        var (_, etag) = await GetAsync(client, created.Id);

        await (await PutAsync(client, created.Id, new { name = "Rust 2" }, null)).ShouldBeProblemAsync(HttpStatusCode.PreconditionRequired, "if_match_required");
        await (await PutAsync(client, created.Id, new { name = "Rust 2" }, new EntityTagHeaderValue("\"999\""))).ShouldBeProblemAsync(
            HttpStatusCode.PreconditionFailed, "concurrency_conflict");

        // Renaming keeps the revision: nothing in the sandbox changes.
        var renamed = await PutAsync(client, created.Id, new
        {
            name = "Rust stable",
            description = "Another description",
            baseImage = "otomo-sandbox-base:dev",
            dockerfileFragment = "RUN apt-get update && apt-get install -y rustc",
            setupScript = "cargo --version",
            envVars = new Dictionary<string, string> { ["RUST_LOG"] = "info" },
        }, etag);
        renamed.StatusCode.ShouldBe(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));
        var renamedDto = (await renamed.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!;
        renamedDto.Name.ShouldBe("Rust stable");
        renamedDto.Revision.ShouldBe(created.Revision);

        // A different setup script is a new revision.
        var changed = await PutAsync(client, created.Id, new { name = "Rust stable", baseImage = "otomo-sandbox-base:dev", setupScript = "rustup update" },
            renamed.Headers.ETag);
        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(Ct));
        (await changed.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!.Revision.ShouldNotBe(created.Revision);

        await (await client.PostAsJsonAsync("/api/sandbox-templates", new { name = "Rust stable" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "name_taken");
        await (await client.PostAsJsonAsync("/api/sandbox-templates", new { name = "Bad", envVars = new Dictionary<string, string> { ["OTOMO_X"] = "1" } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "reserved_env_name");
        await (await client.PostAsJsonAsync("/api/sandbox-templates", new { name = "Bad", repos = new[] { new { url = "file:///etc" } } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_repo_url");
        await (await client.PostAsJsonAsync("/api/sandbox-templates", new { name = "Bad", repos = new[] { new { url = "https://x.test/a.git", path = "../up" } } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_repo_path");

        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/sandbox-templates/{created.Id}");
        delete.Headers.IfMatch.Add(changed.Headers.ETag!);
        (await client.SendAsync(delete, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Secret_values_become_secrets_and_are_never_returned()
    {
        const string token = "ghp_template_secret_value_9876";
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync("/api/sandbox-templates", new
        {
            name = "With secrets",
            secretEnvVars = new Dictionary<string, object> { ["GH_TOKEN"] = new { value = token } },
            repos = new[] { new { url = "https://github.com/example/private.git", path = "private", token } },
        }, OtomoJson.Options, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        text.ShouldNotContain(token);
        var dto = (await response.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!;
        var env = dto.SecretEnvVars.ShouldHaveSingleItem();
        env.Name.ShouldBe("GH_TOKEN");
        env.Hint.ShouldBe("9876");
        dto.Repos.ShouldHaveSingleItem().HasCredential.ShouldBeTrue();
        (await client.GetStringAsync("/api/sandbox-templates", Ct)).ShouldNotContain(token);

        // Keeping the secret: an update without a value keeps the same secret.
        var (_, etag) = await GetAsync(client, dto.Id);
        var kept = await PutAsync(client, dto.Id, new
        {
            name = "With secrets",
            secretEnvVars = new Dictionary<string, object> { ["GH_TOKEN"] = new { } },
            repos = new[] { new { url = "https://github.com/example/private.git", path = "private", secretId = dto.Repos[0].SecretId } },
        }, etag);
        kept.StatusCode.ShouldBe(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync(Ct));
        var keptDto = (await kept.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!;
        keptDto.SecretEnvVars[0].SecretId.ShouldBe(env.SecretId);
        keptDto.Revision.ShouldBe(dto.Revision);

        // Removing them deletes the secrets the template created.
        var removed = await PutAsync(client, dto.Id, new { name = "With secrets" }, kept.Headers.ETag);
        removed.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var db = app.CreateDbContext();
        (await db.Secrets.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_template_in_use_cannot_be_deleted()
    {
        await using var app = SandboxTestApp.Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Used" });
        var (client, _, _) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);

        var (_, etag) = await GetAsync(client, template.Id);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/sandbox-templates/{template.Id}");
        delete.Headers.IfMatch.Add(etag);
        var problem = await (await client.SendAsync(delete, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        problem.Detail!.ShouldContain("agent Builder");
    }

    [Fact]
    public async Task Build_starts_in_the_background_and_reports_through_the_provider()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(client, new { name = "Built", dockerfileFragment = "RUN echo hi" });

        var response = await client.PostAsync($"/api/sandbox-templates/{template.Id}/build", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var started = (await response.Content.ReadFromJsonAsync<TemplateBuildStarted>(OtomoJson.Options, Ct))!;
        started.Revision.ShouldBe(template.Revision);

        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(app.Provider().BuildLog.Any(l => l.Contains(template.ImageTag, StringComparison.Ordinal))), "the build");
        app.Provider().Builds.ShouldBe(1);
    }

    [Fact]
    public async Task Build_without_an_engine_is_503()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(client, new { name = "Built", dockerfileFragment = "RUN echo hi" });
        app.Provider().EngineStatus = new EngineStatus("Docker", EngineStatus.Unavailable, Error: "socket missing");

        await (await client.PostAsync($"/api/sandbox-templates/{template.Id}/build", null, Ct)).ShouldBeProblemAsync(
            HttpStatusCode.ServiceUnavailable, "sandbox_unavailable");
    }

    /// <summary>SB-09 acceptance through the server: a new setup script reruns setup on rebuild.</summary>
    [Fact]
    public async Task Changing_the_setup_script_reruns_setup_on_rebuild()
    {
        await using var app = SandboxTestApp.Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Setup", setupScript = "echo first" });
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        var manager = app.Manager();

        await manager.GetSessionAsync(agentId, Ct);
        await manager.GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        session.ExecCalls.Count(c => c.Command.Contains(".otomo/setup-", StringComparison.Ordinal)).ShouldBe(1);

        var (_, etag) = await GetAsync(client, template.Id);
        var updated = await PutAsync(client, template.Id, new { name = "Setup", setupScript = "echo second" }, etag);
        var revision = (await updated.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!.Revision;
        revision.ShouldNotBe(template.Revision);

        await manager.EnsureRunningAsync(sandboxId, recreate: true, Ct);

        session.ExecCalls.Count(c => c.Command.Contains(".otomo/setup-", StringComparison.Ordinal)).ShouldBe(2);
        session.ReadText($"~/.otomo/setup-{revision}.sh").ShouldBe("echo second");
        session.FileExists($"~/.otomo/setup-{revision}.done").ShouldBeTrue();
        await using var db = app.CreateDbContext();
        (await db.Sandboxes.FindAsync([sandboxId], Ct))!.TemplateRevision.ShouldBe(revision);
    }
}
