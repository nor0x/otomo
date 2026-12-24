using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-02 and HD-03: home packs with versions. The built-in pack is served from the assembly, the local pack is created on
/// first use and written with If-Match, installed packs are read-only, clones copy what a design uses, restore makes a new
/// version, and deleting a pack resets home preferences that chose it.
/// </summary>
public sealed class HomePackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Theme = """{ "title": "Neon", "scheme": "dark", "tokens": { "background": "#120428", "font-body": "asset:assets/neon.woff2" }, "css": "themes/neon.css" }""";

    private static string GridDesign(string theme = "neon", string extraBlock = "") => $$"""
        {
          "title": "Wall",
          "theme": "{{theme}}",
          "layout": {
            "kind": "grid",
            "blocks": [
              { "id": "room", "type": "room", "x": 0, "y": 0, "w": 8, "h": 4 },
              { "id": "inbox", "type": "inbox", "x": 8, "y": 0, "w": 4, "h": 4 }{{extraBlock}}
            ]
          }
        }
        """;

    private static async Task<HomePackSummaryDto> LocalAsync(HttpClient client)
    {
        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        return page.Items.Single(p => p.Key == HomeRef.LocalKey);
    }

    private static async Task<int> StampAsync(HttpClient client, Guid id)
    {
        var response = await client.GetAsync($"/api/home/packs/{id}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return int.Parse(response.Headers.ETag!.Tag.Trim('"'), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<HttpResponseMessage> WriteAsync(HttpClient client, Guid id, object files, int? stamp, string? note = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/home/packs/{id}/files")
        {
            Content = JsonContent.Create(new { files, changeNote = note }),
        };
        if (stamp is { } s)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{s}\""));
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<HomePackWriteResultDto> WriteOkAsync(HttpClient client, Guid id, object files, string? note = null)
    {
        var response = await WriteAsync(client, id, files, await StampAsync(client, id), note);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<HomePackWriteResultDto>(Ct))!;
    }

    private static async Task<string> FileAsync(HttpClient client, Guid id, string path, string version = "current")
    {
        var response = await client.GetAsync($"/api/home/packs/{id}/versions/{version}/files/{path}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    /// <summary>A pack as installed from a zip (HD-10 adds the import endpoints).</summary>
    private static async Task<Guid> InstallAsync(OtomoAppFactory app, Dictionary<string, string> files)
    {
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<HomePackService>();
        var pack = await service.InstallAsync(files.ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Value)),
            new HomePackSource("file", null, null, "test"), default, Ct);
        return pack.Id;
    }

    private static Dictionary<string, string> SynthwavePack() => new()
    {
        ["pack.json"] = """
            {
              "schema": "otomo.pack/v1", "name": "synthwave", "title": "Synthwave", "version": "1.2.0",
              "author": { "id": "nor0x", "name": "Johnny" }, "homeApi": 1, "tags": ["retro"],
              "themes": [{ "name": "synthwave", "file": "themes/synthwave.json" }],
              "designs": [
                { "name": "command-center", "title": "Command center", "file": "designs/command-center.json", "preview": "previews/command-center.png" },
                { "name": "party", "file": "designs/party.json" }
              ],
              "blocks": [{ "name": "radar", "title": "Agent radar", "file": "blocks/radar/block.json" }]
            }
            """,
        ["themes/synthwave.json"] = """{ "title": "Synthwave", "scheme": "dark", "tokens": { "primary": "#ff2bd6" }, "background": { "image": "asset:assets/grid.svg" }, "css": "themes/synthwave.css" }""",
        ["themes/synthwave.css"] = ".hud { color: var(--primary); }",
        ["assets/grid.svg"] = """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"/>""",
        ["previews/command-center.png"] = "png-bytes",
        ["blocks/radar/block.json"] = """{ "title": "Agent radar", "entry": "index.html", "data": ["agents"] }""",
        ["blocks/radar/index.html"] = "<!doctype html><canvas></canvas>",
        ["designs/command-center.json"] = """
            { "title": "Command center", "theme": "synthwave",
              "layout": { "kind": "grid", "blocks": [
                { "id": "room", "type": "room", "x": 0, "y": 0, "w": 8, "h": 5 },
                { "id": "radar", "type": "script:radar", "x": 8, "y": 0, "w": 4, "h": 5 } ] } }
            """,
        ["designs/party.json"] = """{ "title": "Party", "theme": "otomo/otomo#default", "options": { "title": "Raid night" }, "layout": { "kind": "template", "template": "designs/party.liquid", "css": "designs/party.css" } }""",
        ["designs/party.liquid"] = """<otomo-block type="script:radar"></otomo-block><img src="asset:assets/grid.svg">""",
        ["designs/party.css"] = ".slot { color: red; }",
    };

    [Fact]
    public async Task The_built_in_pack_is_listed_first_served_from_the_assembly_and_read_only()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();

        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        page.Items[0].Key.ShouldBe(HomeRef.BuiltInKey);
        page.Items[0].Kind.ShouldBe(HomePackKind.BuiltIn);
        page.Items.ShouldContain(p => p.Key == HomeRef.LocalKey && p.Kind == HomePackKind.Local && p.CurrentVersion == 1);

        var builtIn = (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{WellKnownIds.BuiltInHomePack}", OtomoJson.Options, Ct))!;
        builtIn.Items.Select(i => i.Ref).ShouldBe(
            ["otomo/otomo#default", "otomo/otomo#mission", "otomo/otomo#terminal", "otomo/otomo#synthwave", "otomo/otomo#pixel",
             "otomo/otomo#realm", "otomo/otomo#doodle", "otomo/otomo#room", "otomo/otomo#mission-control", "otomo/otomo#kanban", "otomo/otomo#terminal",
             "otomo/otomo#synthwave", "otomo/otomo#pixel-party", "otomo/otomo#realm", "otomo/otomo#doodle", "otomo/otomo#horizon", "otomo/otomo#realm-map"],
            ignoreOrder: true);
        var room = JsonElement.Parse(await FileAsync(client, WellKnownIds.BuiltInHomePack, "designs/room.json"));
        room.GetProperty("layout").GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString()).ShouldBe(["room", "board"]);

        var file = await client.GetAsync($"/api/home/packs/{WellKnownIds.BuiltInHomePack}/versions/1/files/themes/default.json", Ct);
        file.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        file.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("sandbox");
        file.Headers.CacheControl!.ToString().ShouldContain("immutable");

        await (await WriteAsync(client, WellKnownIds.BuiltInHomePack, new Dictionary<string, string> { ["themes/x.json"] = "{}" }, 0))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "pack_read_only");
        await (await client.DeleteAsync($"/api/home/packs/{WellKnownIds.BuiltInHomePack}", Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "pack_read_only");
    }

    [Fact]
    public async Task The_built_in_pack_is_valid()
    {
        // Without home data and rendered against the catalog's sample data (HD-14): no errors, warnings or removals.
        foreach (var data in new JsonElement?[] { null, HomeCatalog.SampleData })
        {
            var validation = await HomePackValidator.ValidateAsync(BuiltInHomePack.Files, 25 * 1024 * 1024, null, data, Ct);
            validation.Errors.ShouldBeEmpty(string.Join("\n", validation.Errors));
            validation.Warnings.ShouldBeEmpty(string.Join("\n", validation.Warnings));
            validation.Removed.ShouldBeEmpty(string.Join("\n", validation.Removed));
        }
        BuiltInHomePack.Designs.ShouldBe(["room", "mission-control", "kanban", "terminal", "synthwave", "pixel-party", "realm", "doodle"], ignoreOrder: true);
        BuiltInHomePack.Themes.ShouldBe(["default", "mission", "terminal", "synthwave", "pixel", "realm", "doodle"], ignoreOrder: true);
    }

    [Fact]
    public async Task Validate_checks_changes_without_saving_and_writes_report_what_is_removed()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        var template = new Dictionary<string, object?>
        {
            ["designs/hud.json"] = """{ "layout": { "kind": "template", "template": "designs/hud.liquid", "css": "designs/hud.css" } }""",
            ["designs/hud.liquid"] = "<h1>{{ user.name }}</h1>\n<script>alert(1)</script>\n<otomo-block type=\"room\"></otomo-block>",
            ["designs/hud.css"] = "@import url(https://x/a.css);\n.hud { color: red; }",
        };

        var response = await client.PostAsJsonAsync($"/api/home/packs/{local.Id}/validate", new { files = template }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var result = (await response.Content.ReadFromJsonAsync<HomePackValidationDto>(Ct))!;
        result.Valid.ShouldBeTrue();
        result.Errors.ShouldBeEmpty();
        result.Removed.Select(r => (r.Path, r.Code, r.Line)).ShouldBe([("designs/hud.liquid", "html_removed", (int?)2), ("designs/hud.css", "css_removed", 1)]);
        (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{local.Id}", OtomoJson.Options, Ct))!.CurrentVersion.ShouldBe(1);

        template["designs/hud.liquid"] = "<p>\n{{ user.name | shout }}</p>";
        var invalid = (await (await client.PostAsJsonAsync($"/api/home/packs/{local.Id}/validate", new { files = template }, Ct))
            .Content.ReadFromJsonAsync<HomePackValidationDto>(Ct))!;
        invalid.Valid.ShouldBeFalse();
        invalid.Errors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("liquid_filter"),
            e => e.Line.ShouldBe(2),
            e => e.Column.ShouldBe(1));

        // The built-in pack can be checked as it is.
        var checkBuiltIn = await client.PostAsJsonAsync($"/api/home/packs/{WellKnownIds.BuiltInHomePack}/validate", new { files = new { } }, Ct);
        checkBuiltIn.StatusCode.ShouldBe(HttpStatusCode.OK, await checkBuiltIn.Content.ReadAsStringAsync(Ct));
        (await checkBuiltIn.Content.ReadFromJsonAsync<HomePackValidationDto>(Ct))!.Valid.ShouldBeTrue();

        template["designs/hud.liquid"] = "<h1>{{ user.name }}</h1>\n<script>alert(1)</script>";
        var written = await WriteOkAsync(client, local.Id, template);
        written.Removed.Select(r => r.Code).ShouldBe(["html_removed", "css_removed"]);
    }

    [Fact]
    public async Task Writes_to_the_local_pack_make_versions_with_etags_and_a_manifest_from_the_files()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        var stamp = await StampAsync(client, local.Id);
        var files = new Dictionary<string, object?>
        {
            ["themes/neon.json"] = Theme,
            ["themes/neon.css"] = ".hud { color: var(--primary); }",
            ["assets/neon.woff2"] = new { base64 = Convert.ToBase64String([0x77, 0x4f, 0x46, 0x32]) },
            ["designs/wall.json"] = GridDesign(),
        };

        (await WriteAsync(client, local.Id, files, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        await (await WriteAsync(client, local.Id, files, stamp + 7)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var response = await WriteAsync(client, local.Id, files, stamp, "First wall");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Headers.ETag!.Tag.ShouldBe($"\"{stamp + 1}\"");
        (await response.Content.ReadFromJsonAsync<HomePackWriteResultDto>(Ct))!.Version.ShouldBe(2);
        await (await WriteAsync(client, local.Id, files, stamp)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");

        var pack = (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{local.Id}", OtomoJson.Options, Ct))!;
        pack.CurrentVersion.ShouldBe(2);
        pack.Items.Select(i => (i.Kind, i.Ref, i.Title)).ShouldBe([("theme", "local/local#neon", "Neon"), ("design", "local/local#wall", "Wall")]);
        pack.Files.Select(f => f.Path).ShouldContain("pack.json");
        (await FileAsync(client, local.Id, "themes/neon.css")).ShouldBe(".hud { color: var(--primary); }");
        (await client.GetByteArrayAsync($"/api/home/packs/{local.Id}/versions/2/files/assets/neon.woff2", Ct)).ShouldBe([0x77, 0x4f, 0x46, 0x32]);

        // Deleting the theme's CSS while the theme still names it is invalid.
        var invalid = await (await WriteAsync(client, local.Id, new Dictionary<string, object?> { ["themes/neon.css"] = null }, stamp + 1))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_pack");
        invalid.Errors!.Keys.ShouldBe(["themes/neon.json#/css"]);
        await (await WriteAsync(client, local.Id, new Dictionary<string, object?> { ["pack.json"] = "{}" }, stamp + 1))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "managed_file");
        await (await WriteAsync(client, local.Id, new Dictionary<string, object?> { ["../evil.json"] = "{}" }, stamp + 1))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_pack");
        await (await WriteAsync(client, local.Id, new Dictionary<string, object?> { ["designs/bad.json"] = GridDesign(extraBlock: """, { "id": "room", "type": "clock", "x": 10, "y": 4, "w": 4, "h": 1 }""") }, stamp + 1))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_pack");

        var versions = (await client.GetFromJsonAsync<List<HomePackVersionDto>>($"/api/home/packs/{local.Id}/versions", Ct))!;
        versions.Select(v => (v.Number, v.ChangeNote)).ShouldBe([(2, "First wall"), (1, "Created")]);
        versions[0].CreatedByUserId.ShouldNotBeNull();
    }

    [Fact]
    public async Task Invalid_items_are_reported_by_file_and_pointer()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        var stamp = await StampAsync(client, local.Id);

        var response = await WriteAsync(client, local.Id, new Dictionary<string, object?>
        {
            ["designs/wall.json"] = GridDesign(theme: "missing"),
            ["designs/broken.json"] = "{ \"layout\": ",
        }, stamp);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, text);
        var errors = JsonElement.Parse(text).GetProperty("issues").EnumerateArray()
            .Select(e => (e.GetProperty("path").GetString(), e.GetProperty("code").GetString())).ToList();
        errors.ShouldContain(("designs/wall.json#/theme", "item_not_found"));
        errors.ShouldContain(("designs/broken.json", "invalid_json"));
    }

    [Fact]
    public async Task Restore_saves_an_earlier_version_as_a_new_one()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        await WriteOkAsync(client, local.Id, new Dictionary<string, object?> { ["designs/wall.json"] = GridDesign(theme: "otomo/otomo#default") });
        await WriteOkAsync(client, local.Id, new Dictionary<string, object?> { ["designs/wall.json"] = null, ["designs/calm.json"] = GridDesign(theme: "otomo/otomo#default") });

        var restore = await client.PostAsync($"/api/home/packs/{local.Id}/versions/2/restore", null, Ct);
        restore.StatusCode.ShouldBe(HttpStatusCode.OK, await restore.Content.ReadAsStringAsync(Ct));
        (await restore.Content.ReadFromJsonAsync<HomePackWriteResultDto>(Ct))!.Version.ShouldBe(4);
        var pack = (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{local.Id}", OtomoJson.Options, Ct))!;
        pack.Items.Select(i => i.Name).ShouldBe(["wall"]);
        (await client.GetFromJsonAsync<List<HomePackVersionDto>>($"/api/home/packs/{local.Id}/versions", Ct))![0].ChangeNote.ShouldBe("Restored version 2");
        await (await client.PostAsync($"/api/home/packs/{local.Id}/versions/9/restore", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "version_not_found");
    }

    [Fact]
    public async Task Clones_copy_the_theme_blocks_template_preview_and_assets_a_design_uses()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var synthwave = await InstallAsync(app, SynthwavePack());

        var grid = await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "nor0x/synthwave#command-center" }, Ct);
        grid.StatusCode.ShouldBe(HttpStatusCode.Created, await grid.Content.ReadAsStringAsync(Ct));
        (await grid.Content.ReadFromJsonAsync<CloneHomeDesignResultDto>(Ct))!.Ref.ShouldBe("local/local#command-center");
        var local = await LocalAsync(client);
        var pack = (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{local.Id}", OtomoJson.Options, Ct))!;
        pack.Files.Select(f => f.Path).ShouldBe([
            "assets/grid.svg", "blocks/radar/block.json", "blocks/radar/index.html", "designs/command-center.json", "pack.json",
            "previews/command-center.png", "themes/synthwave.css", "themes/synthwave.json"], ignoreOrder: true);
        pack.Items.Single(i => i.Kind == "design").PreviewUrl.ShouldNotBeNull();
        var design = JsonElement.Parse(await FileAsync(client, local.Id, "designs/command-center.json"));
        design.GetProperty("theme").GetString().ShouldBe("synthwave");
        design.GetProperty("layout").GetProperty("blocks")[1].GetProperty("type").GetString().ShouldBe("script:radar");

        // The template design keeps the built-in theme by reference and reuses the block and asset copied before.
        var party = await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "nor0x/synthwave#party", newName = "my-party" }, Ct);
        party.StatusCode.ShouldBe(HttpStatusCode.Created, await party.Content.ReadAsStringAsync(Ct));
        var partyDesign = JsonElement.Parse(await FileAsync(client, local.Id, "designs/my-party.json"));
        partyDesign.GetProperty("theme").GetString().ShouldBe("otomo/otomo#default");
        partyDesign.GetProperty("layout").GetProperty("template").GetString().ShouldBe("designs/my-party.liquid");
        (await FileAsync(client, local.Id, "designs/my-party.liquid")).ShouldContain("type=\"script:radar\"");
        (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{local.Id}", OtomoJson.Options, Ct))!.Items.Count(i => i.Kind == "block").ShouldBe(1);

        // A second copy of the same design gets a free name; a name asked for that is taken is a conflict.
        var again = await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "nor0x/synthwave#command-center" }, Ct);
        (await again.Content.ReadFromJsonAsync<CloneHomeDesignResultDto>(Ct))!.Ref.ShouldBe("local/local#command-center-2");
        await (await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "nor0x/synthwave#party", newName = "my-party" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "name_taken");
        await (await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "nor0x/synthwave#nothing" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "item_not_found");
        await (await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "someone/else#x" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "pack_not_found");

        // The built-in Room copies with its theme.
        var room = await client.PostAsJsonAsync("/api/home/designs/clone", new { @ref = "otomo/otomo#room" }, Ct);
        room.StatusCode.ShouldBe(HttpStatusCode.Created, await room.Content.ReadAsStringAsync(Ct));
        JsonElement.Parse(await FileAsync(client, local.Id, "designs/room.json")).GetProperty("theme").GetString().ShouldBe("default");
        (await FileAsync(client, local.Id, "themes/default.json")).ShouldContain("\"scheme\": \"both\"");

        // The installed pack itself is unchanged.
        (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{synthwave}", OtomoJson.Options, Ct))!.CurrentVersion.ShouldBe(1);
    }

    [Fact]
    public async Task Installed_packs_are_read_only_and_never_serve_html()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var id = await InstallAsync(app, SynthwavePack());
        var pack = (await client.GetFromJsonAsync<HomePackDto>($"/api/home/packs/{id}", OtomoJson.Options, Ct))!;
        (pack.Key, pack.Kind, pack.Version, pack.Author, pack.Source!.Kind).ShouldBe(("nor0x/synthwave", HomePackKind.Installed, "1.2.0", "Johnny", "file"));

        await (await WriteAsync(client, id, new Dictionary<string, string> { ["themes/x.json"] = "{}" }, await StampAsync(client, id)))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "pack_read_only");
        await (await client.PostAsync($"/api/home/packs/{id}/versions/1/restore", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "pack_read_only");
        await (await client.GetAsync($"/api/home/packs/{id}/versions/current/files/blocks/radar/index.html", Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "not_served");
        (await FileAsync(client, id, "assets/grid.svg")).ShouldStartWith("<svg");
    }

    [Fact]
    public async Task Deleting_an_installed_pack_resets_home_preferences_that_chose_it()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var id = await InstallAsync(app, SynthwavePack());
        var home = await client.GetAsync("/api/preferences/home", Ct);
        (await home.Content.ReadFromJsonAsync<PreferenceDto>(Ct))!.IsDefault.ShouldBeTrue();
        using (var put = new HttpRequestMessage(HttpMethod.Put, "/api/preferences/home")
        {
            Content = JsonContent.Create(new { designId = "nor0x/synthwave#command-center", phoneDesignId = "otomo/otomo#room" }),
        })
        {
            put.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            (await client.SendAsync(put, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await client.DeleteAsync($"/api/home/packs/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var after = (await client.GetFromJsonAsync<PreferenceDto>("/api/preferences/home", Ct))!.Value;
        after.GetProperty("designId").ValueKind.ShouldBe(JsonValueKind.Null);
        after.GetProperty("phoneDesignId").GetString().ShouldBe("otomo/otomo#room");
        await (await client.GetAsync($"/api/home/packs/{id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "pack_not_found");
        await using (var db = app.CreateDbContext())
        {
            (await db.Files.CountAsync(f => f.Origin == FileOrigin.HomePack, Ct)).ShouldBe(0);
        }

        var local = await LocalAsync(client);
        await (await client.DeleteAsync($"/api/home/packs/{local.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "pack_read_only");
    }

    [Fact]
    public async Task Home_preferences_accept_only_design_references()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/preferences/home") { Content = JsonContent.Create(new { designId = "room" }) };
        put.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
        await (await client.SendAsync(put, Ct)).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "invalid_preference");
    }

    [Fact]
    public async Task Only_the_last_versions_are_kept_with_their_files()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        for (var i = 0; i < HomePackService.KeepVersions + 2; i++)
        {
            await WriteOkAsync(client, local.Id, new Dictionary<string, object?> { ["README.md"] = $"Version {i}" });
        }
        var versions = (await client.GetFromJsonAsync<List<HomePackVersionDto>>($"/api/home/packs/{local.Id}/versions", Ct))!;
        versions.Count.ShouldBe(HomePackService.KeepVersions);
        versions[^1].Number.ShouldBe(4);
        await (await client.GetAsync($"/api/home/packs/{local.Id}/versions/3/files/README.md", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "version_not_found");

        // The READMEs of the kept versions and the one manifest they share; the pruned READMEs are gone.
        await using var db = app.CreateDbContext();
        (await db.Files.CountAsync(f => f.Origin == FileOrigin.HomePack, Ct)).ShouldBe(HomePackService.KeepVersions + 1);
    }

    // ---- Resolving designs for the surface (HD-05) ----

    [Fact]
    public async Task Resolving_a_design_gives_tokens_fonts_background_and_sanitized_scoped_css()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        await WriteOkAsync(client, local.Id, new Dictionary<string, object>
        {
            ["themes/neon.json"] = """
                { "title": "Neon", "scheme": "both",
                  "tokens": { "radius": "2px", "font-body": "asset:assets/neon.woff2", "font-mono": "jetbrains-mono",
                              "light": { "background": "#ffffff" }, "dark": { "background": "#120428" } },
                  "background": { "image": "asset:assets/grid.svg", "size": "cover", "position": "bottom", "overlay": "#12042899" },
                  "css": "themes/neon.css", "appWide": true }
                """,
            ["themes/neon.css"] = "@import url(https://evil.example/x.css); body { background: url(asset:assets/grid.svg); } .hud { position: fixed; }",
            ["assets/neon.woff2"] = new { base64 = Convert.ToBase64String([0x77, 0x4f, 0x46, 0x32]) },
            ["assets/grid.svg"] = """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"/>""",
            ["designs/wall.json"] = GridDesign(),
        });

        var design = (await client.GetFromJsonAsync<HomeResolvedDesignDto>("/api/home/designs/resolve?ref=local/local%23wall", OtomoJson.Options, Ct))!;
        design.Ref.ShouldBe("local/local#wall");
        design.Title.ShouldBe("Wall");
        design.Version.ShouldBe(2);
        design.Layout.GetProperty("blocks").GetArrayLength().ShouldBe(2);
        design.Template.ShouldBeNull();
        var theme = design.Theme.ShouldNotBeNull();
        theme.Ref.ShouldBe("local/local#neon");
        theme.Scheme.ShouldBe("both");
        theme.AppWide.ShouldBeTrue();
        theme.Light!["background"].ShouldBe("#ffffff");
        theme.Dark!["background"].ShouldBe("#120428");
        theme.Dark["radius"].ShouldBe("2px");
        theme.Dark["font-mono"].ShouldBe("jetbrains-mono");
        var font = theme.Fonts.ShouldHaveSingleItem();
        theme.Dark["font-body"].ShouldBe(font.Family);
        font.Url.ShouldStartWith("/api/home/assets/");
        theme.Background!.Image.ShouldStartWith("/api/home/assets/");
        theme.Background.Position.ShouldBe("bottom");
        theme.Background.Overlay.ShouldBe("#12042899");

        // The CSS is the server's: scoped, the import gone, assets rewritten.
        design.Css.ShouldNotContain("@import");
        design.Css.ShouldNotContain("evil.example");
        design.Css.ShouldContain("[data-home-surface]");
        design.Css.ShouldContain(theme.Background.Image!);
        design.Css.ShouldNotContain("asset:");
        design.Removed.ShouldContain(r => r.Code == "css_removed");
        design.Assets.Keys.Order(StringComparer.Ordinal).ShouldBe(["assets/grid.svg", "assets/neon.woff2"]);
        design.Assets["assets/grid.svg"].ShouldBe(theme.Background.Image);

        // Assets by hash: the font and the SVG (passive content); unknown hashes are not served.
        var fontResponse = await client.GetAsync(font.Url, Ct);
        fontResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await fontResponse.Content.ReadAsByteArrayAsync(Ct)).ShouldBe([0x77, 0x4f, 0x46, 0x32]);
        fontResponse.Headers.CacheControl!.ToString().ShouldContain("immutable");
        var svg = await client.GetAsync(theme.Background.Image, Ct);
        svg.Content.Headers.ContentType!.MediaType.ShouldBe("image/svg+xml");
        svg.Headers.GetValues("Content-Security-Policy").Single().ShouldBe(ArtifactEndpoints.PassiveContentCsp);
        await (await client.GetAsync($"/api/home/assets/{new string('a', 64)}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "asset_not_found");
        (await client.GetAsync("/api/home/assets/not-a-hash", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Resolving_the_built_in_room_template_designs_and_missing_items()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var room = (await client.GetFromJsonAsync<HomeResolvedDesignDto>("/api/home/designs/resolve?ref=otomo/otomo%23room", OtomoJson.Options, Ct))!;
        room.PackKind.ShouldBe(HomePackKind.BuiltIn);
        room.Theme!.Ref.ShouldBe("otomo/otomo#default");
        room.Theme.Light.ShouldBeEmpty();
        room.Css.ShouldBeEmpty();

        await InstallAsync(app, SynthwavePack());
        var party = (await client.GetFromJsonAsync<HomeResolvedDesignDto>("/api/home/designs/resolve?ref=nor0x/synthwave%23party", OtomoJson.Options, Ct))!;
        party.Template.ShouldBe("""<otomo-block type="script:radar"></otomo-block><img src="asset:assets/grid.svg">""");
        party.Css.ShouldContain("[data-home-surface] .slot");
        party.Options!.Value.GetProperty("title").GetString().ShouldBe("Raid night");
        room.Options.ShouldBeNull();
        party.Theme!.Ref.ShouldBe("otomo/otomo#default");

        await (await client.GetAsync("/api/home/designs/resolve?ref=nor0x/synthwave%23nope", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "item_not_found");
        await (await client.GetAsync("/api/home/designs/resolve?ref=someone/missing%23x", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "pack_not_found");
        await (await client.GetAsync("/api/home/designs/resolve?ref=bad", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_ref");
        await (await client.GetAsync("/api/home/designs/resolve?ref=otomo/otomo%23room&version=7", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "version_not_found");
    }

    [Fact]
    public async Task Preview_resolves_a_local_design_with_unsaved_files_and_saves_nothing()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var local = await LocalAsync(client);
        await WriteOkAsync(client, local.Id, new Dictionary<string, object>
        {
            ["designs/wall.json"] = """{ "title": "Wall", "layout": { "kind": "template", "template": "designs/wall.liquid", "css": "designs/wall.css" } }""",
            ["designs/wall.liquid"] = "<h1>Saved</h1>",
            ["designs/wall.css"] = "h1 { color: red; }",
        });

        var response = await client.PostAsJsonAsync($"/api/home/packs/{local.Id}/preview?design=wall", new
        {
            files = new Dictionary<string, object?>
            {
                ["designs/wall.liquid"] = "<h1>Draft</h1>",
                ["designs/wall.css"] = "@import url(https://evil.example/x.css); h1 { color: blue; }",
            },
        }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var draft = (await response.Content.ReadFromJsonAsync<HomeResolvedDesignDto>(OtomoJson.Options, Ct))!;
        draft.Template.ShouldBe("<h1>Draft</h1>");
        draft.Css.ShouldContain("blue");
        draft.Css.ShouldNotContain("evil.example");
        draft.Removed.ShouldNotBeEmpty();

        var saved = (await client.GetFromJsonAsync<HomeResolvedDesignDto>("/api/home/designs/resolve?ref=local/local%23wall", OtomoJson.Options, Ct))!;
        saved.Template.ShouldBe("<h1>Saved</h1>");
        (await FileAsync(client, local.Id, "designs/wall.liquid")).ShouldBe("<h1>Saved</h1>");

        // A design the draft deletes, and designs of other packs, have no preview.
        var deleted = await client.PostAsJsonAsync($"/api/home/packs/{local.Id}/preview?design=wall",
            new { files = new Dictionary<string, object?> { ["designs/wall.json"] = null } }, Ct);
        deleted.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var builtIn = await client.PostAsJsonAsync($"/api/home/packs/{Otomo.Core.WellKnownIds.BuiltInHomePack}/preview?design=room",
            new { files = new Dictionary<string, object?>() }, Ct);
        await builtIn.ShouldBeProblemAsync(HttpStatusCode.BadRequest, "pack_read_only");
    }

}
