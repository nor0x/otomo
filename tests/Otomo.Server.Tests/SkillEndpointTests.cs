using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Sandbox.Fake;
using Otomo.Server.Endpoints;
using Otomo.Server.Skills;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>SK-02: the skill library over HTTP, including replace/versioning, file edits with ETags and usage checks.</summary>
public sealed class SkillEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "skills", name);

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string url, byte[] zip)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "file", "skill.zip");
        return await client.PostAsync(url, form, Ct);
    }

    private static async Task<T> OkAsync<T>(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString()!;
    }

    private static Task<HttpResponseMessage> PutFileAsync(HttpClient client, Guid id, string path, string content, int? version)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/skills/{id}/files/{path}") { Content = new StringContent(content, Encoding.UTF8, "text/plain") };
        if (version is { } v)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        }
        return client.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> SendWithEtagAsync(HttpClient client, HttpMethod method, string url, int version, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{version}\""));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: OtomoJson.Options);
        }
        return client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Import_lists_previews_and_replaces_with_a_new_version()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var zip = SkillArchiveTests.ZipFolder(Fixture("pdf-report"), "pdf-report");

        var preview = await OkAsync<SkillPreviewDto>(await UploadAsync(client, "/api/skills/preview", zip));
        (preview.Name, preview.ExistingSkillId).ShouldBe(("pdf-report", null));
        preview.SkillMd.ShouldContain("# PDF report");
        preview.Files.Select(f => f.Path).ShouldBe(["SKILL.md", "references/style.md", "scripts/build.py"]);

        var skill = await OkAsync<SkillDetailDto>(await UploadAsync(client, "/api/skills/import", zip), HttpStatusCode.Created);
        (skill.Name, skill.Source, skill.Version, skill.Enabled).ShouldBe(("pdf-report", SkillSource.Uploaded, 1, true));
        skill.AllowedTools.ShouldBe(["shell", "write_file"]);
        skill.Files.Single(f => f.Path == "scripts/build.py").IsText.ShouldBeTrue();
        if (!OperatingSystem.IsWindows())
        {
            skill.Files.Single(f => f.Path == "scripts/build.py").Executable.ShouldBeTrue();
        }

        var list = await client.GetFromJsonAsync<List<SkillSummaryDto>>("/api/skills", OtomoJson.Options, Ct);
        var summary = list!.Where(s => s.Source != SkillSource.BuiltIn).ShouldHaveSingleItem();
        (summary.FileCount, summary.HasScripts).ShouldBe((3, true));

        // Same name: 409 unless replace; identical content keeps the version, changed content makes a new one.
        (await ErrorCodeAsync(await UploadAsync(client, "/api/skills/import", zip), HttpStatusCode.Conflict)).ShouldBe("already_exists");
        (await OkAsync<SkillPreviewDto>(await UploadAsync(client, "/api/skills/preview", zip))).ExistingSkillId.ShouldBe(skill.Id);
        (await OkAsync<SkillDetailDto>(await UploadAsync(client, "/api/skills/import?replace=true", zip), HttpStatusCode.Created)).Version.ShouldBe(1);

        using var changed = new MemoryStream();
        using (var archive = new ZipArchive(changed, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in new[] { ("SKILL.md", File.ReadAllText(Fixture("pdf-report/SKILL.md"))), ("references/style.md", "# New style\n") })
            {
                await using var stream = archive.CreateEntry($"pdf-report/{path}").Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), Ct);
            }
        }
        var replaced = await OkAsync<SkillDetailDto>(await UploadAsync(client, "/api/skills/import?replace=true", changed.ToArray()), HttpStatusCode.Created);
        (replaced.Id, replaced.Version).ShouldBe((skill.Id, 2));
        replaced.ContentHash.ShouldNotBe(skill.ContentHash);
        replaced.Files.Select(f => f.Path).ShouldBe(["SKILL.md", "references/style.md"]);
        (await client.GetStringAsync($"/api/skills/{skill.Id}/files/references/style.md", Ct)).ShouldBe("# New style\n");

        // Hostile archives never get in.
        (await ErrorCodeAsync(await UploadAsync(client, "/api/skills/import", await File.ReadAllBytesAsync(Fixture("traversal.zip"), Ct)), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_skill");
        (await ErrorCodeAsync(await UploadAsync(client, "/api/skills/import", await File.ReadAllBytesAsync(Fixture("symlink.zip"), Ct)), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_skill");
    }

    [Fact]
    public async Task Authored_skills_are_edited_file_by_file_with_etags()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var created = await client.PostAsJsonAsync("/api/skills", new { name = "notes", description = "Take notes. Use when asked for notes.", body = "# Notes\n" }, OtomoJson.Options, Ct);
        var skill = await OkAsync<SkillDetailDto>(created, HttpStatusCode.Created);
        created.Headers.ETag!.Tag.ShouldBe("\"1\"");
        (skill.Source, skill.Version).ShouldBe((SkillSource.Authored, 1));
        skill.SkillMd.ShouldStartWith("---\nname: notes\ndescription: Take notes. Use when asked for notes.\n---\n# Notes");
        (await ErrorCodeAsync(await client.PostAsJsonAsync("/api/skills", new { name = "notes", description = "x" }, OtomoJson.Options, Ct), HttpStatusCode.Conflict))
            .ShouldBe("already_exists");
        (await ErrorCodeAsync(await client.PostAsJsonAsync("/api/skills", new { name = "Not Valid", description = "x" }, OtomoJson.Options, Ct), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_skill");

        (await PutFileAsync(client, skill.Id, "references/tips.md", "tip", null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var v2 = await OkAsync<SkillDetailDto>(await PutFileAsync(client, skill.Id, "references/tips.md", "tip", 1));
        v2.Version.ShouldBe(2);
        (await PutFileAsync(client, skill.Id, "references/tips.md", "stale", 1)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ErrorCodeAsync(await PutFileAsync(client, skill.Id, "scripts%5C..%5C..%5Cescape.sh", "x", 2), HttpStatusCode.BadRequest)).ShouldBe("invalid_skill");
        (await ErrorCodeAsync(await PutFileAsync(client, skill.Id, "SKILL.md", "---\nname: renamed\ndescription: x\n---\n", 2), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_skill");
        var v3 = await OkAsync<SkillDetailDto>(await PutFileAsync(client, skill.Id, "scripts/run.sh", "#!/bin/sh\necho hi\n", 2));
        v3.Files.Single(f => f.Path == "scripts/run.sh").Executable.ShouldBeTrue();

        var file = await client.GetAsync($"/api/skills/{skill.Id}/files/SKILL.md", Ct);
        file.Content.Headers.ContentType!.ToString().ShouldStartWith("text/plain");
        file.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("sandbox");
        (await client.GetAsync($"/api/skills/{skill.Id}/files/missing.md", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var v4 = await OkAsync<SkillDetailDto>(await SendWithEtagAsync(client, HttpMethod.Patch, $"/api/skills/{skill.Id}", 3, new { description = "Take better notes." }));
        (v4.Version, v4.Description).ShouldBe((4, "Take better notes."));
        v4.SkillMd.ShouldContain("description: Take better notes.");
        var v5 = await OkAsync<SkillDetailDto>(await SendWithEtagAsync(client, HttpMethod.Delete, $"/api/skills/{skill.Id}/files/references/tips.md", 4));
        v5.Files.Select(f => f.Path).ShouldBe(["SKILL.md", "scripts/run.sh"]);
        (await ErrorCodeAsync(await SendWithEtagAsync(client, HttpMethod.Delete, $"/api/skills/{skill.Id}/files/SKILL.md", 5), HttpStatusCode.BadRequest))
            .ShouldBe("invalid_skill");

        (await client.PutAsJsonAsync($"/api/skills/{skill.Id}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<SkillDetailDto>($"/api/skills/{skill.Id}", OtomoJson.Options, Ct))!.Enabled.ShouldBeFalse();

        var export = await client.GetAsync($"/api/skills/{skill.Id}/export", Ct);
        export.Content.Headers.ContentDisposition!.FileName.ShouldNotBeNull().ShouldContain("notes.zip");
        using var zip = new ZipArchive(new MemoryStream(await export.Content.ReadAsByteArrayAsync(Ct)));
        zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ShouldBe(["notes/SKILL.md", "notes/scripts/run.sh"]);
    }

    [Fact]
    public async Task Skills_in_use_cannot_be_deleted_and_built_ins_are_read_only()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var skill = await OkAsync<SkillDetailDto>(
            await client.PostAsJsonAsync("/api/skills", new { name = "deploy", description = "Deploy the app." }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        var (_, agent) = await AgentEndpointTests.CreateAsync(client, new { name = "Deployer", config = new AgentConfig { SkillIds = [skill.Id] } });

        (await client.GetFromJsonAsync<SkillDetailDto>($"/api/skills/{skill.Id}", OtomoJson.Options, Ct))!.UsedBy.ShouldBe(["Deployer"]);
        (await client.GetFromJsonAsync<List<SkillSummaryDto>>("/api/skills", OtomoJson.Options, Ct))!.Single(s => s.Id == skill.Id).UsedByAgents.ShouldBe(1);
        (await ErrorCodeAsync(await client.DeleteAsync($"/api/skills/{skill.Id}", Ct), HttpStatusCode.Conflict)).ShouldBe("in_use");
        (await client.PostAsync($"/api/agents/{agent.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/agents/{agent.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Built-ins: no edits, no replace, no delete; duplicate to edit.
        await using (var db = app.CreateDbContext())
        {
            await db.Skills.Where(s => s.Id == skill.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Source, SkillSource.BuiltIn), Ct);
        }
        (await ErrorCodeAsync(await PutFileAsync(client, skill.Id, "x.md", "x", 1), HttpStatusCode.Conflict)).ShouldBe("skill_read_only");
        (await ErrorCodeAsync(await client.DeleteAsync($"/api/skills/{skill.Id}", Ct), HttpStatusCode.Conflict)).ShouldBe("skill_read_only");
        var copy = await OkAsync<SkillDetailDto>(
            await client.PostAsJsonAsync($"/api/skills/{skill.Id}/duplicate", new { name = "deploy-copy" }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (copy.Name, copy.Source, copy.Description).ShouldBe(("deploy-copy", SkillSource.Authored, "Deploy the app."));
        (await client.DeleteAsync($"/api/skills/{copy.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetAsync($"/api/skills/{copy.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Agent_packages_carry_skill_files_to_another_server()
    {
        byte[] package;
        await using (var first = new OtomoAppFactory())
        {
            using var client = await first.AuthenticatedClientAsync();
            var skill = await OkAsync<SkillDetailDto>(
                await UploadAsync(client, "/api/skills/import", SkillArchiveTests.ZipFolder(Fixture("pdf-report"), "pdf-report")), HttpStatusCode.Created);
            var (_, agent) = await AgentEndpointTests.CreateAsync(client, new { name = "Reporter", config = new AgentConfig { SkillIds = [skill.Id], Sandbox = new SandboxSettings { Enabled = true } } });
            package = await client.GetByteArrayAsync($"/api/agents/{agent.Id}/export", Ct);
        }

        await using var second = new OtomoAppFactory();
        using var target = await second.AuthenticatedClientAsync();
        using var form = new MultipartFormDataContent { { new ByteArrayContent(package), "package", "agent.zip" } };
        var result = await OkAsync<ImportAgentResultDto>(await target.PostAsync("/api/agents/import", form, Ct), HttpStatusCode.Created);
        result.Warnings.ShouldContain(w => w.Contains("Skill 'pdf-report' was imported"));
        var imported = (await target.GetFromJsonAsync<List<SkillSummaryDto>>("/api/skills", OtomoJson.Options, Ct))!.Where(s => s.Source != SkillSource.BuiltIn).ShouldHaveSingleItem();
        imported.FileCount.ShouldBe(3);
        (await target.GetStringAsync($"/api/skills/{imported.Id}/files/references/style.md", Ct)).ShouldContain("sentence case");
    }

    [Fact]
    public async Task A_sandbox_start_syncs_the_agents_skills()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var skill = await OkAsync<SkillDetailDto>(
            await UploadAsync(client, "/api/skills/import", SkillArchiveTests.ZipFolder(Fixture("pdf-report"), "pdf-report")), HttpStatusCode.Created);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with { SkillIds = [skill.Id] }, "Reporter");

        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.ReadText("~/.otomo/skills/pdf-report/references/style.md").ShouldContain("sentence case");
        session.ReadText("~/.otomo/skills/.manifest.json").ShouldContain(skill.ContentHash);
        // Only skill files: nothing else lands in the skills folder.
        session.ArchiveUploads.ShouldHaveSingleItem().Entries.ShouldAllBe(e => e.StartsWith("/home/agent/.otomo/skills/pdf-report", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Built_in_skills_are_seeded_read_only_and_served_from_the_server()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var builtIns = (await client.GetFromJsonAsync<List<SkillSummaryDto>>("/api/skills", OtomoJson.Options, Ct))!.Where(s => s.Source == SkillSource.BuiltIn).ToList();
        // home-design (spec 26 HD-11) has no scripts: agents use it with the home tools, not in the sandbox.
        builtIns.Select(s => s.Name).ShouldBe(["docx", "home-design", "pdf", "pptx", "vega-lite-chart", "web-app", "xlsx"]);
        builtIns.ShouldAllBe(s => s.Version == 1 && s.Enabled && s.FileCount >= (s.Name == "home-design" ? 1 : 2));
        builtIns.Select(s => s.Id).ShouldBe(builtIns.Select(s => WellKnownIds.BuiltInSkills[s.Name]));
        builtIns.Where(s => s.HasScripts).Select(s => s.Name).ShouldBe(["docx", "pdf", "pptx", "vega-lite-chart", "web-app", "xlsx"]);

        var docx = await client.GetFromJsonAsync<SkillDetailDto>($"/api/skills/{WellKnownIds.BuiltInSkills["docx"]}", OtomoJson.Options, Ct);
        docx!.Files.Single(f => f.Path == "scripts/md_to_docx.py").Executable.ShouldBeTrue();
        (await client.GetStringAsync($"/api/skills/{docx.Id}/files/scripts/md_to_docx.py", Ct)).ShouldStartWith("#!/usr/bin/env python3");
        (await ErrorCodeAsync(await PutFileAsync(client, docx.Id, "SKILL.md", "x", docx.Version), HttpStatusCode.Conflict)).ShouldBe("skill_read_only");
        (await client.PutAsJsonAsync($"/api/skills/{docx.Id}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var copy = await OkAsync<SkillDetailDto>(
            await client.PostAsJsonAsync($"/api/skills/{docx.Id}/duplicate", new { name = "company-docx" }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (copy.Source, copy.Files.Count).ShouldBe((SkillSource.Authored, docx.Files.Count));
        copy.SkillMd.ShouldBe(docx.SkillMd.Replace("name: docx", "name: company-docx", StringComparison.Ordinal)); // nothing else changes

        // Reseeding keeps the version and the user's enabled flag; changed content (a server update) is a new version.
        await using (var db = app.CreateDbContext())
        {
            await new BuiltInSkillSeed(Microsoft.Extensions.Logging.Abstractions.NullLogger<BuiltInSkillSeed>.Instance).SeedAsync(db, Ct);
            await db.SaveChangesAsync(Ct);
            var row = await db.Skills.SingleAsync(s => s.Id == docx.Id, Ct);
            (row.Version, row.Enabled).ShouldBe((1, false));
            row.ContentHash = "stale";
            await db.SaveChangesAsync(Ct);
            await new BuiltInSkillSeed(Microsoft.Extensions.Logging.Abstractions.NullLogger<BuiltInSkillSeed>.Instance).SeedAsync(db, Ct);
            await db.SaveChangesAsync(Ct);
            row = await db.Skills.SingleAsync(s => s.Id == docx.Id, Ct);
            (row.Version, row.Enabled, row.ContentHash).ShouldBe((2, false, BuiltInSkills.Archives["docx"].ContentHash));
        }
    }
}
