using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Outputs;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Otomo.Server.Skills;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-11: the home tools with D71's approval rule. Drafts in the local pack need no approval even in mode Ask;
/// a write to the active design and <c>set_home_design</c> ask with the design before and after; invalid files are a
/// tool error with their paths; agents write only the local pack; <c>install_home_pack</c> asks with the import preview
/// and installs the zip the user saw; agents with workspace control get the <c>home-design</c> skill.
/// </summary>
public sealed class HomeToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Approval mode Ask: drafts must still run without asking.</summary>
    private static AgentConfig Designer() => new()
    {
        WorkspaceControl = new WorkspaceControlSettings { Enabled = true },
        Approval = new ApprovalPolicy { Mode = ApprovalMode.Ask },
    };

    internal const string Wall = """
        { "title": "Wall", "layout": { "kind": "grid", "blocks": [
          { "id": "hello", "type": "greeting", "x": 0, "y": 0, "w": 12, "h": 1 } ] } }
        """;

    /// <summary>Answers the agent's approvals until the run ends (with <paramref name="before"/> run first); returns them in order.</summary>
    private static async Task<List<JsonElement>> ApproveAllAsync(
        OtomoAppFactory app, HttpClient client, Guid agentId, Guid runId, Func<int, Task>? before = null)
    {
        var approvals = new List<JsonElement>();
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            var pending = await db.InputRequests.AsNoTracking()
                .Where(r => r.AgentId == agentId && r.Status == InputRequestStatus.Pending && r.Kind == InputRequestKind.Approval)
                .OrderBy(r => r.CreatedAt).ToListAsync(Ct);
            foreach (var request in pending)
            {
                if (before is not null)
                {
                    await before(approvals.Count);
                }
                approvals.Add(request.Payload);
                var answer = await client.PostAsJsonAsync($"/api/input-requests/{request.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
                answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
            }
            var run = await db.Runs.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
            return run.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled;
        }, "the run to end");
        return approvals;
    }

    private static async Task<HomePackDto> LocalAsync(HttpClient client)
    {
        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        return (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{page.Items.Single(p => p.Key == HomeRef.LocalKey).Id}", OtomoJson.Options, Ct))!;
    }

    internal static Dictionary<string, byte[]> AuroraPack(string version) => new()
    {
        ["pack.json"] = Encoding.UTF8.GetBytes($$"""
            { "schema": "otomo.pack/v1", "name": "aurora", "title": "Aurora", "version": "{{version}}", "author": { "id": "ana" }, "homeApi": 1,
              "designs": [{ "name": "wall", "file": "designs/wall.json" }] }
            """),
        ["designs/wall.json"] = Encoding.UTF8.GetBytes(Wall),
    };

    internal static byte[] Zip(IReadOnlyDictionary<string, byte[]> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    internal sealed class FakeFetcher : IHomePackFetcher
    {
        public Dictionary<string, byte[]> Responses { get; } = new(StringComparer.Ordinal);

        public Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct) =>
            Task.FromResult(Responses.TryGetValue(uri.ToString(), out var body)
                ? new FetchedContent(uri, 200, "application/zip", null, body)
                : new FetchedContent(uri, 404, "text/plain", null, []));
    }

    [Fact]
    public async Task Drafts_need_no_approval_while_the_active_design_and_choosing_it_ask()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var designer = await AgentScripts.CreateAgentAsync(client, "designer", "Designer", Designer(), approvals: true);
        var bad = """{ "layout": { "kind": "grid", "blocks": [{ "id": "a", "type": "no-such-block", "x": 0, "y": 0, "w": 1, "h": 1 }] } }""";
        scripts.Script("designer",
            Turns.Tool("get_home", new { }),
            Turns.Tool("read_home_files", new { pack = "otomo/otomo", design = "room" }),
            Turns.Tool("write_home_files", new { files = new Dictionary<string, string> { ["designs/wall.json"] = Wall }, changeNote = "Draft a wall" }),
            Turns.Tool("validate_home_files", new { files = new Dictionary<string, string> { ["designs/bad.json"] = bad } }),
            Turns.Tool("write_home_files", new { files = new Dictionary<string, string> { ["designs/bad.json"] = bad }, changeNote = "Broken" }),
            Turns.Tool("edit_home_file", new { path = "designs/wall.json", edits = new[] { new { oldText = "\"Wall\"", newText = "\"Wall 2\"" } }, changeNote = "Rename" }),
            Turns.Tool("set_home_design", new { design = "local/local#wall" }),
            Turns.Tool("edit_home_file", new { path = "designs/wall.json", edits = new[] { new { oldText = "\"Wall 2\"", newText = "\"Wall 3\"" } }, changeNote = "Live rename" }),
            Turns.Tool("write_home_files", new { files = new Dictionary<string, string> { ["pack.json"] = "{}" }, changeNote = "Sneaky" }),
            Turns.Tool("edit_home_file", new { path = "designs/wall.json", edits = new[] { new { oldText = "missing", newText = "x" } }, changeNote = "Nothing" }),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, designer.Id);
        var runId = (await SubmitAsync(client, thread.Id, "make me a wall")).RunId;
        var approvals = await ApproveAllAsync(app, client, designer.Id, runId);

        // Only choosing the design and changing it once it is active asked.
        approvals.Select(a => a.GetProperty("toolName").GetString()).ShouldBe(["set_home_design", "edit_home_file"]);
        var choose = approvals[0];
        choose.GetProperty("summary").GetString().ShouldBe("Designer (@designer) wants to: Show the design local/local#wall on your home page.");
        var preview = choose.GetProperty("preview");
        preview.GetProperty("kind").GetString().ShouldBe(HomeControl.PreviewKind);
        preview.GetProperty("before").GetProperty("ref").GetString().ShouldBe("otomo/otomo#room");
        preview.GetProperty("before").GetProperty("design").GetProperty("title").GetString().ShouldBe("Room");
        preview.GetProperty("after").GetProperty("design").GetProperty("title").GetString().ShouldBe("Wall 2");
        var live = approvals[1];
        live.GetProperty("summary").GetString()!.ShouldContain("Change the design local/local#wall on your home page");
        var files = live.GetProperty("preview");
        files.GetProperty("before").GetProperty("design").GetProperty("title").GetString().ShouldBe("Wall 2");
        files.GetProperty("after").GetProperty("design").GetProperty("title").GetString().ShouldBe("Wall 3");
        files.GetProperty("before").GetProperty("files").GetProperty("designs/wall.json").GetString()!.ShouldContain("\"Wall 2\"");
        files.GetProperty("after").GetProperty("files").GetProperty("designs/wall.json").GetString()!.ShouldContain("\"Wall 3\"");

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results.Count.ShouldBe(10);
        var home = JsonElement.Parse(results[0].Text);
        home.GetProperty("active").GetProperty("home").GetString().ShouldBe("otomo/otomo#room");
        home.GetProperty("packs").EnumerateArray().Single(p => p.GetProperty("key").GetString() == HomeRef.LocalKey).GetProperty("writable").GetBoolean().ShouldBeTrue();
        home.GetProperty("catalog").GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()).ShouldContain("screen");
        home.GetProperty("note").GetString()!.ShouldContain("home-design");
        var read = JsonElement.Parse(results[1].Text);
        read.GetProperty("writable").GetBoolean().ShouldBeFalse();
        read.GetProperty("contents").GetProperty("designs/room.json").GetString()!.ShouldContain("\"room\"");
        read.GetProperty("contents").GetProperty("themes/default.json").GetString()!.ShouldContain("Default");
        var written = JsonElement.Parse(results[2].Text);
        written.GetProperty("previews").GetProperty("local/local#wall").GetString().ShouldBe("/?preview=local%2Flocal%23wall");
        var validation = JsonElement.Parse(results[3].Text);
        validation.GetProperty("valid").GetBoolean().ShouldBeFalse();
        // Invalid files are a tool error that names the file; nothing is saved.
        results[4].Status.ShouldBe("Error");
        results[4].Text.ShouldContain("designs/bad.json");
        results[4].Text.ShouldContain("nothing was saved");
        results[5].Status.ShouldBe("Ok", results[5].Text);
        results[6].Status.ShouldBe("Ok", results[6].Text);
        results[7].Status.ShouldBe("Ok", results[7].Text);
        results[8].Status.ShouldBe("Error");
        results[8].Text.ShouldContain("managed_file");
        results[9].Status.ShouldBe("Error");
        results[9].Text.ShouldContain("edit_not_found");

        var local = await LocalAsync(client);
        local.Items.Select(i => i.Ref).ShouldBe(["local/local#wall"]);
        var versions = (await client.GetFromJsonAsync<List<HomePackVersionDto>>($"/api/home/packs/{local.Id}/versions", OtomoJson.Options, Ct))!;
        versions.Where(v => v.CreatedByAgentId == designer.Id).Select(v => v.ChangeNote).ShouldBe(["Live rename", "Rename", "Draft a wall"]);
        var preference = (await client.GetFromJsonAsync<PreferenceDto>("/api/preferences/home", Ct))!.Value;
        preference.GetProperty("designId").GetString().ShouldBe("local/local#wall");
    }

    [Fact]
    public async Task Agents_write_only_the_local_pack()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<HomePackService>().InstallAsync(AuroraPack("1.0.0"),
                new HomePackSource("file", null, null, "test"), default, Ct);
        }
        var designer = await AgentScripts.CreateAgentAsync(client, "designer", "Designer", Designer(), approvals: true);
        scripts.Script("designer",
            Turns.Tool("read_home_files", new { pack = "ana/aurora", paths = new[] { "designs/wall.json", "designs/none.json" } }),
            // The same path as the installed pack's: it lands in the local pack.
            Turns.Tool("write_home_files", new { files = new Dictionary<string, string> { ["designs/wall.json"] = Wall.Replace("Wall", "Mine", StringComparison.Ordinal) }, changeNote = "Copy" }),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, designer.Id);
        var runId = (await SubmitAsync(client, thread.Id, "copy aurora")).RunId;
        (await ApproveAllAsync(app, client, designer.Id, runId)).ShouldBeEmpty();

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        var read = JsonElement.Parse(results[0].Text);
        read.GetProperty("writable").GetBoolean().ShouldBeFalse();
        read.GetProperty("missing").EnumerateArray().Select(m => m.GetString()).ShouldBe(["designs/none.json"]);
        results[1].Status.ShouldBe("Ok", results[1].Text);
        await using var db = app.CreateDbContext();
        var aurora = await db.HomePacks.AsNoTracking().SingleAsync(p => p.Key == "ana/aurora", Ct);
        aurora.CurrentVersionNumber.ShouldBe(1);
        (await LocalAsync(client)).Items.Single().Title.ShouldBe("Mine");
        // No tool takes a pack to write, and the write tools say where they write.
        var writers = Orchestration.WorkspaceControl.Tools.Where(t => t.Name is "write_home_files" or "edit_home_file" or "upload_home_asset");
        foreach (var writer in writers)
        {
            writer.Schema.GetProperty("properties").TryGetProperty("pack", out var pack).ShouldBeFalse(writer.Name);
            writer.Description.ShouldContain("local/local");
        }
    }

    [Fact]
    public async Task Installing_a_pack_asks_with_its_preview_and_installs_the_zip_the_user_saw()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var fetcher = new FakeFetcher();
        const string Url = "https://example.com/aurora.otomo-pack.zip";
        fetcher.Responses[Url] = Zip(AuroraPack("1.0.0"));
        await using var app = Create(models);
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IHomePackFetcher>(fetcher);
        };
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var designer = await AgentScripts.CreateAgentAsync(client, "designer", "Designer", Designer());
        scripts.Script("designer",
            Turns.Tool("install_home_pack", new { url = Url }),
            Turns.Tool("install_home_pack", new { url = Url }),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, designer.Id);
        var runId = (await SubmitAsync(client, thread.Id, "install aurora")).RunId;
        // While the first card is open, the file at the URL changes: approving it must not install the other zip.
        var approvals = await ApproveAllAsync(app, client, designer.Id, runId, index =>
        {
            if (index == 0)
            {
                fetcher.Responses[Url] = Zip(AuroraPack("6.6.6"));
            }
            return Task.CompletedTask;
        });

        approvals.Count.ShouldBe(2);
        var first = approvals[0].GetProperty("preview");
        first.GetProperty("kind").GetString().ShouldBe(HomeControl.PreviewKind);
        var import = first.GetProperty("after").GetProperty("import");
        (import.GetProperty("key").GetString(), import.GetProperty("version").GetString()).ShouldBe(("ana/aurora", "1.0.0"));
        approvals[1].GetProperty("preview").GetProperty("after").GetProperty("import").GetProperty("version").GetString().ShouldBe("6.6.6");

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results[0].Status.ShouldBe("Error");
        results[0].Text.ShouldContain("checksum_mismatch");
        results[1].Status.ShouldBe("Ok", results[1].Text);
        var installed = JsonElement.Parse(results[1].Text);
        (installed.GetProperty("key").GetString(), installed.GetProperty("version").GetString()).ShouldBe(("ana/aurora", "6.6.6"));
        installed.GetProperty("designs").EnumerateArray().Select(d => d.GetString()).ShouldBe(["ana/aurora#wall"]);
    }

    [Fact]
    public async Task Agents_with_workspace_control_get_the_home_design_skill()
    {
        BuiltInSkills.Archives.ShouldContainKey("home-design");
        var id = WellKnownIds.BuiltInSkills["home-design"];
        EffectiveSkills.IdsOf(new AgentConfig { WorkspaceControl = new WorkspaceControlSettings { Enabled = true } }, null).ShouldContain(id);
        EffectiveSkills.IdsOf(new AgentConfig(), null).ShouldNotContain(id);

        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var skill = await client.GetFromJsonAsync<JsonElement>($"/api/skills/{id}", OtomoJson.Options, Ct);
        skill.GetProperty("name").GetString().ShouldBe("home-design");
    }
}
