using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Sandbox.Fake;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OT-03: <c>publish_artifact</c> with the fake sandbox — paths and content, versions, exclusions, limits, idempotency.</summary>
public sealed class PublishArtifactToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<(HttpClient Client, Guid AgentId, FakeSandboxSession Session)> SandboxAgentAsync(OtomoAppFactory app, string name = "Builder")
    {
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), name);
        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        return (client, agentId, session);
    }

    /// <summary>The tool results of a thread, oldest first: (status, text, json).</summary>
    internal static async Task<List<(string Status, string Text, JsonElement? Json)>> ResultsAsync(HttpClient client, Guid threadId)
    {
        var entries = (await EntriesAsync(client, threadId)).Items.Where(e => e.Type == EntryTypes.ToolResult);
        return [.. entries.Select(e =>
        {
            var payload = e.Payload.Deserialize<ToolResultPayload>(OtomoJson.Options)!;
            return (payload.Status.ToString(), string.Join("\n", payload.Content.Select(c => c.Text).OfType<string>()), payload.Content.FirstOrDefault(c => c.Json is not null)?.Json);
        })];
    }

    private static async Task<Guid> RunAsync(HttpClient client, Guid agentId, string text = "Publish it.")
    {
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, text)).RunId, RunStatus.Completed);
        return thread.Id;
    }

    [Fact]
    public async Task A_folder_is_published_without_excluded_folders_and_republished_as_a_new_version()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddFile("site/index.html", "<h1>v1</h1>");
        session.AddFile("site/app.js", "console.log(1)");
        session.AddFile("site/node_modules/dep/index.js", "x");
        session.AddFile("site/.git/HEAD", "ref");
        session.AddFile("site/py/__pycache__/m.pyc", "x");
        session.AddSymlink("site/passwd", "/etc/passwd");

        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Landing page", kind = "html", paths = new[] { "workspace/site" }, description = "first cut" }), Turns.Text("Done."));
        var threadId = await RunAsync(client, agentId);

        var result = (await ResultsAsync(client, threadId)).Single();
        result.Status.ShouldBe("Ok", result.Text);
        result.Text.ShouldContain("Published \"Landing page\" (html): version 1, 2 files");
        var json = result.Json!.Value;
        var artifactId = json.GetProperty("artifactId").GetGuid();
        json.GetProperty("versionNumber").GetInt32().ShouldBe(1);
        json.GetProperty("url").GetString().ShouldBe($"/artifacts/{artifactId}?version=1");

        await using (var db = app.CreateDbContext())
        {
            var artifact = await db.Artifacts.SingleAsync(Ct);
            (artifact.Id, artifact.AgentId, artifact.ThreadId, artifact.Kind, artifact.Title).ShouldBe((artifactId, agentId, threadId, OutputKind.Html, "Landing page"));
            var version = await db.ArtifactVersions.SingleAsync(Ct);
            (version.Number, version.EntryPath, artifact.CurrentVersionId).ShouldBe((1, "index.html", version.Id));
            version.Files.Select(f => f.Path).ShouldBe(["app.js", "index.html"]);
            version.Metadata!.Value.GetProperty("description").GetString().ShouldBe("first cut");
            var files = await db.Files.Where(f => f.Origin == FileOrigin.Artifact).ToListAsync(Ct);
            files.Select(f => f.Id).Order().ShouldBe(version.Files.Select(f => f.FileId).Order());
        }
        var entry = (await EntriesAsync(client, threadId)).Items.Single(e => e.Type == EntryTypes.ArtifactPublished);
        entry.Payload.GetProperty("artifactId").GetGuid().ShouldBe(artifactId);

        // A new version of the same artifact.
        session.AddFile("site/index.html", "<h1>v2</h1>");
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Landing page v2", kind = "html", paths = new[] { "/home/agent/workspace/site" }, artifactId }), Turns.Text("Done."));
        var second = (await ResultsAsync(client, await RunAsync(client, agentId))).Single();
        second.Status.ShouldBe("Ok", second.Text);
        second.Json!.Value.GetProperty("versionNumber").GetInt32().ShouldBe(2);
        await using (var db = app.CreateDbContext())
        {
            var artifact = await db.Artifacts.SingleAsync(Ct);
            artifact.Title.ShouldBe("Landing page v2");
            var versions = await db.ArtifactVersions.OrderBy(v => v.Number).ToListAsync(Ct);
            versions.Select(v => v.Number).ShouldBe([1, 2]);
            artifact.CurrentVersionId.ShouldBe(versions[1].Id);
        }
    }

    [Fact]
    public async Task Inline_content_needs_no_sandbox()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Notes", kind = "markdown", content = "# Notes\n\nHello." }), Turns.Text("Done."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var threadId = await RunAsync(client, agentId);

        (await ResultsAsync(client, threadId)).Single().Status.ShouldBe("Ok");
        await using var db = app.CreateDbContext();
        var version = await db.ArtifactVersions.SingleAsync(Ct);
        var file = version.Files.ShouldHaveSingleItem();
        (file.Path, file.MimeType, version.EntryPath).ShouldBe(("document.md", "text/markdown", "document.md"));
        var stored = await db.Files.SingleAsync(f => f.Id == file.FileId, Ct);
        await using var scope = app.Services.CreateAsyncScope();
        var (_, content) = await scope.ServiceProvider.GetRequiredService<Core.Abstractions.IFileService>().OpenAsync(stored.Id, Ct);
        using var reader = new StreamReader(content);
        (await reader.ReadToEndAsync(Ct)).ShouldBe("# Notes\n\nHello.");
    }

    [Fact]
    public async Task Paths_outside_the_workspace_links_and_wrong_targets_are_refused()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddFile("real/report.md", "# r");
        session.AddSymlink("linked", "/home/agent/workspace/real");
        session.AddSymlink("report.md", "/etc/passwd");
        session.AddFile("/home/agent/.ssh/id_rsa", "secret");
        models.Script(
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "../.ssh/id_rsa" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "/home/agent/.ssh/id_rsa" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "report.md" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "linked/report.md" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "missing.md" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "real/report.md" }, entryPath = "other.md" }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "x", kind = "markdown", paths = new[] { "real/report.md" }, artifactId = Guid.CreateVersion7() }),
            Turns.Text("Done."));
        var results = await ResultsAsync(client, await RunAsync(client, agentId));

        results.Select(r => r.Status).ShouldAllBe(s => s == "Error");
        results.Select(r => r.Text[..r.Text.IndexOf(')', StringComparison.Ordinal)]).ShouldBe([
            "Error (invalid_path", "Error (invalid_path", "Error (symlink_not_allowed", "Error (symlink_not_allowed", "Error (file_not_found", "Error (entry_not_found",
            "Error (artifact_not_found"]);
        results.ShouldAllBe(r => !r.Text.Contains("secret", StringComparison.Ordinal));
        await using var db = app.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_new_version_must_keep_the_kind_and_the_agent()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddFile("a.md", "# a");
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "A", kind = "markdown", paths = new[] { "a.md" } }), Turns.Text("Done."));
        var artifactId = (await ResultsAsync(client, await RunAsync(client, agentId))).Single().Json!.Value.GetProperty("artifactId").GetGuid();

        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "A", kind = "html", paths = new[] { "a.md" }, artifactId }), Turns.Text("Done."));
        (await ResultsAsync(client, await RunAsync(client, agentId))).Single().Text.ShouldStartWith("Error (kind_mismatch)");

        var otherId = await CreateAgentAsync(client, null, "Other");
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "A", kind = "markdown", content = "# hijack", artifactId }), Turns.Text("Done."));
        (await ResultsAsync(client, await RunAsync(client, otherId))).Single().Text.ShouldStartWith("Error (artifact_not_found)");
        await using var db = app.CreateDbContext();
        (await db.ArtifactVersions.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Size_and_file_count_limits_apply()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models, new() { ["Otomo:Artifacts:MaxVersionMb"] = "1" });
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddFile("big/data.bin", new byte[1_200_000]);
        for (var i = 0; i <= 2000; i++)
        {
            session.AddFile($"many/f{i}.txt", "x");
        }
        models.Script(
            Turns.Tool(PublishArtifactTool.Name, new { title = "Big", kind = "code", paths = new[] { "big" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "Many", kind = "code", paths = new[] { "many" } }),
            Turns.Text("Done."));
        var results = await ResultsAsync(client, await RunAsync(client, agentId));
        results[0].Text.ShouldStartWith("Error (artifact_too_large)");
        results[1].Text.ShouldStartWith("Error (too_many_files)");
        await using var db = app.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_hostile_archive_from_the_sandbox_publishes_nothing()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddDirectory("evil");
        session.OnDownloadArchive = path =>
        {
            var buffer = new MemoryStream();
            using (var writer = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "ok.txt") { DataStream = new MemoryStream("fine"u8.ToArray()) });
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../../../../etc/cron.d/x") { DataStream = new MemoryStream("evil"u8.ToArray()) });
            }
            buffer.Position = 0;
            return buffer;
        };
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Evil", kind = "code", paths = new[] { "evil" } }), Turns.Text("Done."));
        (await ResultsAsync(client, await RunAsync(client, agentId))).Single().Text.ShouldStartWith("Error (unsafe_archive)");
        await using var db = app.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(0);
        (await db.Files.CountAsync(f => f.Origin == FileOrigin.Artifact, Ct)).ShouldBe(0);
    }

    /// <summary>Crashes once, after the <c>execute</c> phase of a tool task ran and before its result is committed.</summary>
    private sealed class CrashAfterToolExecution : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) =>
            phase == "execute" && Interlocked.Exchange(ref _fired, 1) == 0 ? throw new DurableCrashException("killed during publish") : default;
    }

    [Fact]
    public async Task A_rerun_of_the_same_tool_call_creates_no_duplicate()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Report", kind = "markdown", paths = new[] { "report.md" } }), Turns.Text("Recovered."));
        var faults = new CrashAfterToolExecution();
        await using var first = SandboxTestApp.Create(models);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        var (client, agentId, session) = await SandboxAgentAsync(first);
        session.AddFile("report.md", "# Report");
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "publish");
        await WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");

        // Another server on the same data; its sandbox has no files: the rerun must reuse what was stored.
        await using var second = SandboxTestApp.Create(models, new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct)).EnsureSuccessStatusCode();
        await WaitForRunAsync(client2, submitted.RunId, RunStatus.Completed);

        var result = (await ResultsAsync(client2, thread.Id)).Single();
        result.Status.ShouldBe("Ok", result.Text);
        await using var db = second.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(1);
        (await db.ArtifactVersions.CountAsync(Ct)).ShouldBe(1);
        (await db.Files.CountAsync(f => f.Origin == FileOrigin.Artifact, Ct)).ShouldBe(1);
        (await EntriesAsync(client2, thread.Id)).Items.Count(e => e.Type == EntryTypes.ArtifactPublished).ShouldBe(1);
        Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(first.DataDir, "blobs"), "*", SearchOption.AllDirectories)
            .Single(f => new FileInfo(f).Length == "# Report".Length), Ct)).ShouldBe("# Report");
    }
}
