using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Otomo.Server.Workspaces;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-10: sharing packs. Export from the local pack rewrites references and imports on a fresh server; imports
/// preview first, refuse unsafe zips, private addresses and wrong checksums; GitHub repositories resolve to a release
/// asset or the default branch's archive; updates compare versions; the workspace package carries packs and the preference.
/// </summary>
public sealed class HomeSharingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    private static Dictionary<string, byte[]> AuroraPack(string version = "1.0.0") => new()
    {
        ["pack.json"] = Encoding.UTF8.GetBytes($$"""
            {
              "schema": "otomo.pack/v1", "name": "aurora", "title": "Aurora", "version": "{{version}}", "description": "Northern lights.",
              "author": { "id": "ana", "name": "Ana" }, "homeApi": 1, "license": "MIT",
              "themes": [{ "name": "aurora", "file": "themes/aurora.json" }],
              "designs": [{ "name": "wall", "title": "Wall", "file": "designs/wall.json", "preview": "previews/wall.png" }],
              "blocks": [{ "name": "clock", "title": "Clock", "file": "blocks/clock/block.json" }]
            }
            """),
        ["themes/aurora.json"] = Encoding.UTF8.GetBytes("""{ "title": "Aurora", "scheme": "dark", "tokens": { "primary": "#33ffcc" } }"""),
        ["designs/wall.json"] = Encoding.UTF8.GetBytes("""
            { "title": "Wall", "theme": "aurora", "layout": { "kind": "grid", "blocks": [
              { "id": "room", "type": "room", "x": 0, "y": 0, "w": 8, "h": 4 },
              { "id": "clock", "type": "script:clock", "x": 8, "y": 0, "w": 4, "h": 4 } ] } }
            """),
        ["previews/wall.png"] = Png,
        ["blocks/clock/block.json"] = Encoding.UTF8.GetBytes("""{ "title": "Clock", "entry": "index.html", "data": ["agents", "delegations"], "intents": ["navigate"] }"""),
        ["blocks/clock/index.html"] = Encoding.UTF8.GetBytes("<!doctype html><p>tick</p>"),
    };

    private static byte[] Zip(IReadOnlyDictionary<string, byte[]> files, string prefix = "", string? link = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                var entry = zip.CreateEntry(prefix + path);
                if (path == link)
                {
                    entry.ExternalAttributes = unchecked((int)0xA1FF0000); // a Unix symbolic link
                }
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    private static Dictionary<string, string> Unzip(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] zip, string query = "")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "pack.otomo-pack.zip");
        return await client.PostAsync($"/api/home/packs/import{query}", form, Ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    private static async Task<Guid> LocalIdAsync(HttpClient client)
    {
        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        return page.Items.Single(p => p.Key == HomeRef.LocalKey).Id;
    }

    private static async Task WriteLocalAsync(HttpClient client, object files)
    {
        var id = await LocalIdAsync(client);
        var get = await client.GetAsync($"/api/home/packs/{id}", Ct);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/home/packs/{id}/files") { Content = JsonContent.Create(new { files }) };
        request.Headers.IfMatch.Add(get.Headers.ETag!);
        var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Answers from a table of URLs; anything else is a 404.</summary>
    private sealed class FakeFetcher : IHomePackFetcher
    {
        public Dictionary<string, (int Status, byte[] Body)> Responses { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public FakeFetcher Answer(string url, byte[] body, int status = 200)
        {
            Responses[url] = (status, body);
            return this;
        }

        public FakeFetcher Answer(string url, string json, int status = 200) => Answer(url, Encoding.UTF8.GetBytes(json), status);

        public Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct)
        {
            Requests.Add(uri.ToString());
            var (status, body) = Responses.GetValueOrDefault(uri.ToString(), (404, Encoding.UTF8.GetBytes("{}")));
            return Task.FromResult(new FetchedContent(uri, status, "application/octet-stream", null, body));
        }
    }

    private static OtomoAppFactory WithFetcher(FakeFetcher fetcher)
    {
        var app = Create(new ScriptedModels());
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IHomePackFetcher>(fetcher);
        };
        return app;
    }

    [Fact]
    public async Task A_local_export_imports_on_a_fresh_server_after_a_preview()
    {
        byte[] zip;
        await using (var source = Create(new ScriptedModels()))
        {
            var client = await source.AuthenticatedClientAsync();
            await WriteLocalAsync(client, new Dictionary<string, object?>
            {
                ["themes/neon.json"] = """{ "title": "Neon", "scheme": "dark", "tokens": { "primary": "#ff00aa" }, "background": { "image": "asset:assets/grid.svg" } }""",
                ["assets/grid.svg"] = """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"/>""",
                ["assets/unused.svg"] = """<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"/>""",
                ["blocks/clock/block.json"] = """{ "title": "Clock", "entry": "index.html", "data": ["agents"] }""",
                ["blocks/clock/index.html"] = "<!doctype html><p>tick</p>",
                ["designs/wall.json"] = """
                    { "title": "Wall", "theme": "local/local#neon", "layout": { "kind": "grid", "blocks": [
                      { "id": "room", "type": "room", "x": 0, "y": 0, "w": 8, "h": 4 },
                      { "id": "clock", "type": "script:local/local#clock", "x": 8, "y": 0, "w": 4, "h": 4 } ] } }
                    """,
                ["designs/other.json"] = """{ "title": "Other", "layout": { "kind": "grid", "blocks": [] } }""",
            });
            var localId = await LocalIdAsync(client);

            // The local pack needs a name, an author and a version.
            await (await client.GetAsync($"/api/home/packs/{localId}/export", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_name");
            await (await client.GetAsync($"/api/home/packs/{localId}/export?name=neon&author=me&version=one", Ct))
                .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_version");

            var export = await client.GetAsync($"/api/home/packs/{localId}/export?name=neon&title=Neon%20wall&author=me&version=1.0.0&license=MIT&items=wall", Ct);
            export.StatusCode.ShouldBe(HttpStatusCode.OK, await export.Content.ReadAsStringAsync(Ct));
            export.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("me-neon-1.0.0.otomo-pack.zip");
            zip = await export.Content.ReadAsByteArrayAsync(Ct);
        }

        var files = Unzip(zip);
        files.Keys.ShouldBe(["assets/grid.svg", "blocks/clock/block.json", "blocks/clock/index.html", "designs/wall.json", "pack.json", "themes/neon.json"], ignoreOrder: true);
        files["designs/wall.json"].ShouldContain("me/neon#neon");
        files["designs/wall.json"].ShouldContain("script:me/neon#clock");
        files["designs/wall.json"].ShouldNotContain("local/local");
        var manifest = JsonElement.Parse(files["pack.json"]);
        manifest.GetProperty("name").GetString().ShouldBe("neon");
        manifest.GetProperty("title").GetString().ShouldBe("Neon wall");
        manifest.GetProperty("author").GetProperty("id").GetString().ShouldBe("me");
        manifest.GetProperty("license").GetString().ShouldBe("MIT");

        await using var target = Create(new ScriptedModels());
        var other = await target.AuthenticatedClientAsync();
        var preview = await ReadAsync<HomePackImportPreviewDto>(await UploadAsync(other, zip, "?dryRun=true"), HttpStatusCode.OK);
        preview.Key.ShouldBe("me/neon");
        preview.Version.ShouldBe("1.0.0");
        preview.Replaces.ShouldBeNull();
        preview.Validation.Valid.ShouldBeTrue(string.Join("; ", preview.Validation.Errors.Select(e => e.Message)));
        preview.Items.Select(i => $"{i.Kind}:{i.Name}").ShouldBe(["theme:neon", "design:wall", "block:clock"], ignoreOrder: true);
        preview.Blocks.ShouldHaveSingleItem().Data.ShouldBe(["agents"]);
        preview.Sha256.ShouldBe(Sha(zip));
        (await other.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!.Items
            .ShouldNotContain(p => p.Key == "me/neon");

        var installed = await ReadAsync<HomePackDto>(await UploadAsync(other, zip), HttpStatusCode.Created);
        installed.Key.ShouldBe("me/neon");
        installed.Kind.ShouldBe(HomePackKind.Installed);
        installed.Source!.Kind.ShouldBe("file");
        installed.Source.Sha256.ShouldBe(Sha(zip));
        installed.Items.Select(i => i.Ref).ShouldContain("me/neon#wall");

        // The installed pack exports as it is: the same files.
        var again = await other.GetAsync($"/api/home/packs/{installed.Id}/export", Ct);
        again.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("me-neon-1.0.0.otomo-pack.zip");
        Unzip(await again.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(files, ignoreOrder: true);

        // The same key again is an update of it; an older version needs "Downgrade".
        (await ReadAsync<HomePackImportPreviewDto>(await UploadAsync(other, zip, "?dryRun=true"), HttpStatusCode.OK)).Replaces.ShouldBe("1.0.0");
        var older = Zip(Unzip(zip).ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Key == "pack.json" ? f.Value.Replace("1.0.0", "0.9.0", StringComparison.Ordinal) : f.Value)));
        var downgradePreview = await ReadAsync<HomePackImportPreviewDto>(await UploadAsync(other, older, "?dryRun=true"), HttpStatusCode.OK);
        downgradePreview.Downgrade.ShouldBeTrue();
        await (await UploadAsync(other, older)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "downgrade_required");
        (await ReadAsync<HomePackDto>(await UploadAsync(other, older, "?downgrade=true"), HttpStatusCode.Created)).Version.ShouldBe("0.9.0");
        (await other.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!.Items
            .Count(p => p.Key == "me/neon").ShouldBe(1);
    }

    [Fact]
    public async Task Unsafe_and_broken_zips_are_refused()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var pack = AuroraPack();

        var dotDot = new Dictionary<string, byte[]>(pack) { ["../evil.txt"] = "x"u8.ToArray() };
        await (await UploadAsync(client, Zip(dotDot), "?dryRun=true")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip");
        var absolute = new Dictionary<string, byte[]>(pack) { ["/etc/evil.txt"] = "x"u8.ToArray() };
        await (await UploadAsync(client, Zip(absolute))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip");
        var link = new Dictionary<string, byte[]>(pack) { ["assets/passwd"] = "/etc/passwd"u8.ToArray() };
        (await (await UploadAsync(client, Zip(link, link: "assets/passwd"))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip")).Detail!.ShouldContain("link");
        var bomb = new Dictionary<string, byte[]>(pack) { ["assets/zeros.bin"] = new byte[10 * 1024 * 1024] };
        (await (await UploadAsync(client, Zip(bomb))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip")).Detail!.ShouldContain("times its size");
        await (await UploadAsync(client, "not a zip at all, but long enough"u8.ToArray())).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip");
        var noManifest = new Dictionary<string, byte[]>(pack);
        noManifest.Remove("pack.json");
        await (await UploadAsync(client, Zip(noManifest))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_pack_zip");
        var reserved = new Dictionary<string, byte[]>(pack)
        {
            ["pack.json"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(pack["pack.json"]).Replace("\"ana\"", "\"local\"", StringComparison.Ordinal).Replace("\"aurora\", \"title\"", "\"local\", \"title\"", StringComparison.Ordinal)),
        };
        await (await UploadAsync(client, Zip(reserved), "?dryRun=true")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "reserved_key");

        // One top folder (a GitHub archive) is fine.
        var wrapped = await ReadAsync<HomePackImportPreviewDto>(await UploadAsync(client, Zip(pack, "aurora-main/"), "?dryRun=true"), HttpStatusCode.OK);
        wrapped.Key.ShouldBe("ana/aurora");
        wrapped.Items.Single(i => i.Name == "wall").PreviewDataUrl.ShouldStartWith("data:image/png;base64,");
        wrapped.Blocks.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            b => b.Data.ShouldBe(["agents", "delegations"]),
            b => b.Intents.ShouldBe(["navigate"]));
    }

    [Fact]
    public async Task Url_imports_need_https_and_never_reach_private_addresses()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "http://example.com/a.otomo-pack.zip" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_url");
        await (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "file:///etc/passwd" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_url");
        foreach (var url in new[] { "https://127.0.0.1/a.zip", "https://[::1]/a.zip", "https://169.254.169.254/latest", "https://10.0.0.1/a.zip", "https://localhost/a.zip" })
        {
            await (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url, dryRun = true }, Ct))
                .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "blocked_destination");
        }
    }

    [Fact]
    public async Task Url_imports_check_the_checksum_resolve_GitHub_and_find_updates()
    {
        var v1 = Zip(AuroraPack("1.0.0"));
        var fetcher = new FakeFetcher()
            .Answer("https://example.com/aurora.otomo-pack.zip", v1)
            .Answer("https://api.github.com/repos/ana/aurora/releases/latest", """
                { "tag_name": "v1.0.0", "assets": [
                  { "name": "notes.txt", "browser_download_url": "https://github.com/ana/aurora/releases/download/v1.0.0/notes.txt" },
                  { "name": "ana-aurora-1.0.0.otomo-pack.zip", "browser_download_url": "https://github.com/ana/aurora/releases/download/v1.0.0/ana-aurora-1.0.0.otomo-pack.zip" } ] }
                """)
            .Answer("https://github.com/ana/aurora/releases/download/v1.0.0/ana-aurora-1.0.0.otomo-pack.zip", v1);
        await using var app = WithFetcher(fetcher);
        var client = await app.AuthenticatedClientAsync();

        await (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://example.com/aurora.otomo-pack.zip", sha256 = new string('0', 64) }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "checksum_mismatch");
        await (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://example.com/missing.zip" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "download_failed");

        var preview = await ReadAsync<HomePackImportPreviewDto>(
            await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://github.com/ana/aurora", sha256 = Sha(v1), dryRun = true }, Ct), HttpStatusCode.OK);
        preview.Key.ShouldBe("ana/aurora");
        var installed = await ReadAsync<HomePackDto>(
            await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://github.com/ana/aurora" }, Ct), HttpStatusCode.Created);
        installed.Source.ShouldBe(new HomePackSource("url", "https://github.com/ana/aurora", null, Sha(v1)));
        installed.UpdateAvailable.ShouldBeFalse();

        var none = await ReadAsync<HomePackUpdateDto>(await client.PostAsync($"/api/home/packs/{installed.Id}/check-update", null, Ct), HttpStatusCode.OK);
        none.ShouldBe(new HomePackUpdateDto("1.0.0", "1.0.0", false));

        // A new release: the check finds it and the pack says so; installing it is an import of the same URL.
        var v2 = Zip(AuroraPack("1.1.0"));
        fetcher.Answer("https://api.github.com/repos/ana/aurora/releases/latest", """
            { "assets": [{ "name": "ana-aurora-1.1.0.otomo-pack.zip", "browser_download_url": "https://github.com/ana/aurora/releases/download/v1.1.0/ana-aurora-1.1.0.otomo-pack.zip" }] }
            """).Answer("https://github.com/ana/aurora/releases/download/v1.1.0/ana-aurora-1.1.0.otomo-pack.zip", v2);
        var found = await ReadAsync<HomePackUpdateDto>(await client.PostAsync($"/api/home/packs/{installed.Id}/check-update", null, Ct), HttpStatusCode.OK);
        found.ShouldBe(new HomePackUpdateDto("1.0.0", "1.1.0", true));
        (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{installed.Id}", OtomoJson.Options, Ct))!.UpdateAvailable.ShouldBeTrue();
        var update = await ReadAsync<HomePackImportPreviewDto>(
            await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://github.com/ana/aurora", dryRun = true }, Ct), HttpStatusCode.OK);
        update.Replaces.ShouldBe("1.0.0");
        var updated = await ReadAsync<HomePackDto>(
            await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://github.com/ana/aurora" }, Ct), HttpStatusCode.Created);
        updated.Id.ShouldBe(installed.Id);
        updated.Version.ShouldBe("1.1.0");
        updated.UpdateAvailable.ShouldBeFalse();

        // Packs installed from a file have nothing to check.
        var localId = await LocalIdAsync(client);
        await (await client.PostAsync($"/api/home/packs/{localId}/check-update", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "no_source");
    }

    [Fact]
    public async Task A_GitHub_repository_without_a_release_asset_installs_its_default_branch()
    {
        var fetcher = new FakeFetcher()
            .Answer("https://api.github.com/repos/ana/aurora/releases/latest", """{ "message": "Not Found" }""", 404)
            .Answer("https://api.github.com/repos/ana/aurora", """{ "default_branch": "trunk" }""")
            .Answer("https://codeload.github.com/ana/aurora/zip/refs/heads/trunk", Zip(AuroraPack(), "aurora-trunk/"));
        await using var app = WithFetcher(fetcher);
        var client = await app.AuthenticatedClientAsync();

        var installed = await ReadAsync<HomePackDto>(
            await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://github.com/ana/aurora.git" }, Ct), HttpStatusCode.Created);
        installed.Key.ShouldBe("ana/aurora");
        fetcher.Requests.ShouldContain("https://codeload.github.com/ana/aurora/zip/refs/heads/trunk");

        // Uninstalling removes it.
        (await client.DeleteAsync($"/api/home/packs/{installed.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync($"/api/home/packs/{installed.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "pack_not_found");
    }

    [Fact]
    public async Task The_workspace_package_carries_the_packs_and_the_home_preference()
    {
        var v1 = Zip(AuroraPack());
        byte[] package;
        await using (var source = WithFetcher(new FakeFetcher().Answer("https://example.com/aurora.otomo-pack.zip", v1)))
        {
            var client = await source.AuthenticatedClientAsync();
            (await client.PostAsJsonAsync("/api/home/packs/import-url", new { url = "https://example.com/aurora.otomo-pack.zip" }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.Created);
            await WriteLocalAsync(client, new Dictionary<string, object?>
            {
                ["designs/mine.json"] = """{ "title": "Mine", "theme": "ana/aurora#aurora", "layout": { "kind": "grid", "blocks": [] } }""",
            });
            using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/preferences/home")
            {
                Content = JsonContent.Create(new { designId = "ana/aurora#wall", phoneDesignId = "local/local#mine" }),
            })
            {
                put.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
                (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            }
            var export = await client.GetAsync("/api/workspace/export", Ct);
            export.StatusCode.ShouldBe(HttpStatusCode.OK);
            package = await export.Content.ReadAsByteArrayAsync(Ct);
        }

        var entries = Unzip(package).Keys;
        entries.ShouldContain("home/ana/aurora.zip");
        entries.ShouldContain("home/local/local.zip");
        entries.ShouldContain("home/sources.json");
        entries.ShouldContain("preferences/home.json");

        await using var target = Create(new ScriptedModels());
        var other = await target.AuthenticatedClientAsync();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(package);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "package", "workspace.zip");
        var result = await ReadAsync<WorkspaceImportResultDto>(await other.PostAsync("/api/workspace/import", form, Ct), HttpStatusCode.OK);
        var described = string.Join("\n", result.Items.Select(i => $"{i.Kind} {i.Name}: {i.Action} {string.Join(" | ", i.Messages)}"));
        result.Items.ShouldContain(i => i.Kind == "homePack" && i.Name == "ana/aurora" && i.Action == WorkspaceImportAction.Create, described);
        result.Items.ShouldContain(i => i.Kind == "homePack" && i.Name == HomeRef.LocalKey && i.Action == WorkspaceImportAction.Update, described);
        result.Items.ShouldContain(i => i.Kind == "preference" && i.Name == "home" && i.Action == WorkspaceImportAction.Create, described);

        await using (var db = target.CreateDbContext())
        {
            var aurora = await db.HomePacks.AsNoTracking().SingleAsync(p => p.Key == "ana/aurora", Ct);
            aurora.Kind.ShouldBe(HomePackKind.Installed);
            aurora.Source.ShouldBe(new HomePackSource("url", "https://example.com/aurora.otomo-pack.zip", null, Sha(v1)));
        }
        var local = (await other.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{await LocalIdAsync(other)}", OtomoJson.Options, Ct))!;
        local.Items.Select(i => i.Ref).ShouldContain("local/local#mine");
        var home = (await other.GetFromJsonAsync<PreferenceDto>("/api/preferences/home", Ct))!.Value;
        home.GetProperty("designId").GetString().ShouldBe("ana/aurora#wall");
        home.GetProperty("phoneDesignId").GetString().ShouldBe("local/local#mine");

        // Again: everything is there already.
        using var again = new MultipartFormDataContent();
        var second = new ByteArrayContent(package);
        second.Headers.ContentType = new("application/zip");
        again.Add(second, "package", "workspace.zip");
        var repeat = await ReadAsync<WorkspaceImportResultDto>(await other.PostAsync("/api/workspace/import", again, Ct), HttpStatusCode.OK);
        repeat.Items.Where(i => i.Kind == "homePack").ShouldAllBe(i => i.Action == WorkspaceImportAction.Skip);
    }
}
