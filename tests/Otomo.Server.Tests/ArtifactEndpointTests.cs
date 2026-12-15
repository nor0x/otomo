using System.IO.Compression;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime.Artifacts;
using Otomo.Sandbox.Fake;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Hosting;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OT-08: artifact endpoints, the headers of untrusted files, and workspace scoping.</summary>
public sealed class ArtifactEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Page = "<html><body><h1>Hi</h1><script>document.cookie</script></body></html>";

    /// <summary>An agent with a sandbox that publishes a three-file site and a markdown note in one run.</summary>
    private static async Task<(OtomoAppFactory App, HttpClient Client, Guid AgentId, Guid ThreadId)> PublishedAsync()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("publish_artifact", new { title = "Launch site", kind = "html", paths = new[] { "site" } }),
            Turns.Tool("publish_artifact", new { title = "Meeting notes", kind = "markdown", content = "# Notes\n\nShip it." }),
            Turns.Text("Published both."));
        var app = SandboxTestApp.Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Publisher");
        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.AddFile("site/index.html", Page);
        session.AddFile("site/style.css", "h1 { color: red }");
        session.AddFile("site/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Publish.")).RunId, RunStatus.Completed);
        return (app, client, agentId, thread.Id);
    }

    private static async Task<T> OkAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Artifact_files_keep_their_sandbox_csp_and_get_the_security_headers()
    {
        // DP-09: the security headers middleware adds the common headers but never replaces (or loosens) the sandbox
        // policy of untrusted files with the SPA's policy (D16).
        var (app, client, _, threadId) = await PublishedAsync();
        await using var _ = app;
        using var __ = client;
        var site = (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?threadId={threadId}&kind=html", Ct))).Items.ShouldHaveSingleItem();
        foreach (var (path, csp) in new[] { ("index.html", ArtifactEndpoints.ActiveContentCsp), ("style.css", ArtifactEndpoints.PassiveContentCsp) })
        {
            var file = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/{path}", Ct);
            file.StatusCode.ShouldBe(HttpStatusCode.OK);
            file.Headers.GetValues("Content-Security-Policy").ShouldBe([csp]);
            file.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
            file.Headers.GetValues("Referrer-Policy").ShouldBe([SecurityHeaders.ReferrerPolicy]);
            file.Headers.GetValues("Permissions-Policy").ShouldBe([SecurityHeaders.PermissionsPolicy]);
        }
        var list = await client.GetAsync($"/api/artifacts/{site.Id}", Ct);
        list.Headers.GetValues("Content-Security-Policy").ShouldBe([SecurityHeaders.JsonPolicy]);
    }

    [Fact]
    public async Task Html_and_svg_files_are_served_with_the_csp_sandbox_and_nosniff()
    {
        var (app, client, _, threadId) = await PublishedAsync();
        await using var _ = app;
        using var __ = client;
        var site = (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?threadId={threadId}&kind=html", Ct))).Items.ShouldHaveSingleItem();
        site.CurrentVersion!.FileCount.ShouldBe(3);
        site.CurrentVersion.EntryPath.ShouldBe("index.html");

        foreach (var path in new[] { "index.html", "logo.svg" })
        {
            var file = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/{path}", Ct);
            file.StatusCode.ShouldBe(HttpStatusCode.OK);
            file.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox allow-scripts"]);
            file.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
            file.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        }
        var html = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/index.html", Ct);
        html.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        (await html.Content.ReadAsStringAsync(Ct)).ShouldBe(Page);
        (await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/logo.svg", Ct)).Content.Headers.ContentType!.MediaType.ShouldBe("image/svg+xml");

        var css = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/style.css", Ct);
        css.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("sandbox; default-src 'none'");
        css.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        var forced = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/index.html?download=true", Ct);
        forced.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        forced.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox allow-scripts"]);

        await (await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/missing.html", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "file_not_found");
        // Dot segments never reach a file (the client folds them, and paths are matched exactly).
        (await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/files/../index.html", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await (await client.GetAsync($"/api/artifacts/{site.Id}/versions/9", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "version_not_found");

        // A multi-file version downloads as a zip; a single-file one as the file.
        var zip = await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/download", Ct);
        zip.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        zip.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("Launch site v1.zip");
        using (var archive = new ZipArchive(new MemoryStream(await zip.Content.ReadAsByteArrayAsync(Ct))))
        {
            archive.Entries.Select(e => e.FullName).ShouldBe(["index.html", "logo.svg", "style.css"]);
        }
        var notes = (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?threadId={threadId}&kind=markdown", Ct))).Items.Single();
        var single = await client.GetAsync($"/api/artifacts/{notes.Id}/versions/1/download", Ct);
        single.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        (await single.Content.ReadAsStringAsync(Ct)).ShouldBe("# Notes\n\nShip it.");

        var version = await OkAsync<ArtifactVersionDto>(await client.GetAsync($"/api/artifacts/{site.Id}/versions/1", Ct));
        version.Files.Select(f => (f.Path, f.MimeType)).ShouldBe([("index.html", "text/html"), ("logo.svg", "image/svg+xml"), ("style.css", "text/css")], ignoreOrder: true);
        version.HasPreview.ShouldBeFalse();
        await (await client.GetAsync($"/api/artifacts/{site.Id}/versions/1/preview", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "preview_not_found");
    }

    [Fact]
    public async Task Artifacts_are_listed_edited_archived_and_deleted()
    {
        var (app, client, agentId, threadId) = await PublishedAsync();
        await using var _ = app;
        using var __ = client;
        var all = await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?agentId={agentId}", Ct));
        all.Items.Select(a => a.Title).ShouldBe(["Meeting notes", "Launch site"]);
        var first = await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts?limit=1", Ct));
        first.Items.ShouldHaveSingleItem().Title.ShouldBe("Meeting notes");
        var second = await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?limit=1&cursor={first.NextCursor}", Ct));
        second.Items.ShouldHaveSingleItem().Title.ShouldBe("Launch site");
        second.NextCursor.ShouldBeNull();
        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts?q=LAUNCH", Ct))).Items.ShouldHaveSingleItem().Title.ShouldBe("Launch site");
        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?threadId={Guid.CreateVersion7()}", Ct))).Items.ShouldBeEmpty();
        await (await client.GetAsync("/api/artifacts?kind=video", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_kind");

        var site = all.Items.Single(a => a.Title == "Launch site");
        var updated = await OkAsync<ArtifactDetailDto>(await client.PatchAsJsonAsync($"/api/artifacts/{site.Id}", new { title = "  Launch page ", pinned = true }, OtomoJson.Options, Ct));
        (updated.Title, updated.Pinned, updated.ThreadId).ShouldBe(("Launch page", true, (Guid?)threadId));
        updated.Versions.ShouldHaveSingleItem().Number.ShouldBe(1);
        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts?pinned=true", Ct))).Items.ShouldHaveSingleItem().Id.ShouldBe(site.Id);
        await (await client.PatchAsJsonAsync($"/api/artifacts/{site.Id}", new { title = " " }, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_title");

        await (await client.DeleteAsync($"/api/artifacts/{site.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "artifact_not_archived");
        (await client.PostAsync($"/api/artifacts/{site.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts", Ct))).Items.Select(a => a.Title).ShouldBe(["Meeting notes"]);
        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts?archived=true", Ct))).Items.ShouldHaveSingleItem().Archived.ShouldBeTrue();

        List<Guid> fileIds;
        await using (var db = app.CreateDbContext())
        {
            fileIds = [.. (await db.ArtifactVersions.SingleAsync(v => v.ArtifactId == site.Id, Ct)).Files.Select(f => f.FileId)];
        }
        (await client.DeleteAsync($"/api/artifacts/{site.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync($"/api/artifacts/{site.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await using (var db = app.CreateDbContext())
        {
            (await db.ArtifactVersions.CountAsync(v => v.ArtifactId == site.Id, Ct)).ShouldBe(0);
            (await db.Files.CountAsync(f => fileIds.Contains(f.Id), Ct)).ShouldBe(0);
            (await db.Artifacts.CountAsync(Ct)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task Previews_are_served_and_versions_go_to_knowledge_as_artifact_documents()
    {
        var (app, client, _, threadId) = await PublishedAsync();
        await using var _ = app;
        using var __ = client;
        var notes = (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync($"/api/artifacts?threadId={threadId}&kind=markdown", Ct))).Items.Single();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var blob = await scope.ServiceProvider.GetRequiredService<IBlobStore>().PutAsync(new MemoryStream("%PDF-1.7 x"u8.ToArray()), Ct);
            await scope.ServiceProvider.GetRequiredService<DurableHarness>().CommitAsync(tx =>
                tx.Project(new ArtifactPreviewStored(notes.Id, notes.CurrentVersion!.Id, Guid.CreateVersion7(), blob.Sha256, "notes.pdf", blob.SizeBytes)), Ct);
        }
        var preview = await client.GetAsync($"/api/artifacts/{notes.Id}/versions/1/preview", Ct);
        preview.StatusCode.ShouldBe(HttpStatusCode.OK);
        preview.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        preview.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);

        var kb = await KnowledgeTestApp.CreateBaseAsync(app);
        await (await client.PostAsJsonAsync($"/api/artifacts/{notes.Id}/versions/1/to-knowledge", new { knowledgeBaseId = Guid.CreateVersion7() }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "knowledge_base_not_found");
        await using (var check = app.CreateDbContext())
        {
            (await check.Files.CountAsync(f => f.Origin == FileOrigin.Knowledge, Ct)).ShouldBe(0, "the wrong knowledge base left no copy behind");
        }
        var added = await client.PostAsJsonAsync($"/api/artifacts/{notes.Id}/versions/1/to-knowledge", new { knowledgeBaseId = kb.Id }, OtomoJson.Options, Ct);
        added.StatusCode.ShouldBe(HttpStatusCode.Accepted, await added.Content.ReadAsStringAsync(Ct));
        await using var db = app.CreateDbContext();
        var document = await db.KnowledgeDocuments.SingleAsync(Ct);
        (document.Title, document.SourceKind, document.SourceUri).ShouldBe(("Meeting notes", KnowledgeSourceKind.Artifact, $"/artifacts/{notes.Id}?version=1"));
        var copy = await db.Files.SingleAsync(f => f.Id == document.FileId, Ct);
        copy.Origin.ShouldBe(FileOrigin.Knowledge);
        (await db.ArtifactVersions.SingleAsync(v => v.ArtifactId == notes.Id, Ct)).Files.Single().FileId.ShouldNotBe(copy.Id);
    }

    [Fact]
    public async Task One_workspace_cannot_read_another_workspaces_artifacts_or_files()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        Guid other;
        await using (var db = app.CreateDbContext())
        {
            var workspace = new Workspace { Slug = "other-" + Guid.NewGuid().ToString("N")[..6] };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(Ct);
            other = workspace.Id;
        }
        Guid artifactId, fileId;
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(other)))
        {
            var blob = await app.Services.GetRequiredService<IBlobStore>().PutAsync(new MemoryStream("secret"u8.ToArray()), Ct);
            var agent = new Agent { Name = "Other", Slug = "other-agent" };
            db.Agents.Add(agent);
            var file = new FileObject { BlobHash = blob.Sha256, FileName = "secret.md", MimeType = "text/markdown", SizeBytes = blob.SizeBytes, Origin = FileOrigin.Artifact };
            db.Files.Add(file);
            var artifact = new Artifact { AgentId = agent.Id, Kind = OutputKind.Markdown, Title = "Secret" };
            var version = new ArtifactVersion { ArtifactId = artifact.Id, Number = 1, Files = [new ArtifactFile("secret.md", file.Id, "text/markdown", blob.SizeBytes)], EntryPath = "secret.md" };
            artifact.CurrentVersionId = version.Id;
            db.Artifacts.Add(artifact);
            await db.SaveChangesAsync(Ct);
            db.ArtifactVersions.Add(version);
            await db.SaveChangesAsync(Ct);
            (artifactId, fileId) = (artifact.Id, file.Id);
        }

        (await OkAsync<CursorPage<ArtifactDto>>(await client.GetAsync("/api/artifacts", Ct))).Items.ShouldBeEmpty();
        await (await client.GetAsync($"/api/artifacts/{artifactId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await (await client.GetAsync($"/api/artifacts/{artifactId}/versions/1", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await (await client.GetAsync($"/api/artifacts/{artifactId}/versions/1/files/secret.md", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await (await client.GetAsync($"/api/artifacts/{artifactId}/versions/1/download", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await (await client.PatchAsJsonAsync($"/api/artifacts/{artifactId}", new { title = "Mine" }, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        await (await client.DeleteAsync($"/api/artifacts/{artifactId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "artifact_not_found");
        (await client.GetAsync($"/api/files/{fileId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IArtifactStore>().GetAsync(artifactId, Ct)).ShouldBeNull();
        }
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(other)))
        {
            (await db.Artifacts.SingleAsync(Ct)).Title.ShouldBe("Secret", "the other workspace's artifact is untouched");
        }
    }
}
