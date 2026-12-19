using System.Net;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Home;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-08: script blocks. Resolving a design lists the script blocks it uses with their manifest; the frame
/// endpoint inlines the block's own scripts and styles and the SDK, drops external ones, and sends the sandbox and a
/// policy without network; storage keeps 64 KB per block instance and user.
/// </summary>
public sealed class HomeScriptBlockTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpClient Client, Guid Local)> LocalAsync(OtomoAppFactory app)
    {
        var client = await app.AuthenticatedClientAsync();
        var page = (await client.GetFromJsonAsync<CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!;
        return (client, page.Items.Single(p => p.Key == HomeRef.LocalKey).Id);
    }

    private static async Task WriteAsync(HttpClient client, Guid id, object files)
    {
        var etag = (await client.GetAsync($"/api/home/packs/{id}", Ct)).Headers.ETag!;
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/home/packs/{id}/files") { Content = JsonContent.Create(new { files }) };
        request.Headers.IfMatch.Add(etag);
        var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private static readonly Dictionary<string, string> Files = new()
    {
        ["blocks/radar/block.json"] = """{ "title": "Agent radar", "entry": "index.html", "data": ["agents", "delegations"], "intents": ["navigate"], "storage": true, "background": "theme" }""",
        ["blocks/radar/index.html"] = """
            <!doctype html><html><head>
            <meta http-equiv="Content-Security-Policy" content="default-src *">
            <base href="https://evil.example/">
            <link rel="stylesheet" href="radar.css"><link rel="stylesheet" href="https://cdn.example/x.css">
            </head><body><canvas></canvas>
            <script src="radar.js"></script><script src="https://cdn.example/lib.js"></script><script src="../../designs/x.js"></script>
            </body></html>
            """,
        ["blocks/radar/radar.js"] = "console.log('radar'); const s = '</script><img src=x>';",
        ["blocks/radar/radar.css"] = "canvas { width: 100%; }",
        ["assets/ping.png"] = "not really a png",
        ["designs/ops.json"] = """{ "title": "Ops", "layout": { "kind": "grid", "blocks": [{ "id": "radar", "type": "script:radar", "x": 0, "y": 0, "w": 12, "h": 4 }, { "id": "gone", "type": "script:nor0x/missing#radar", "x": 0, "y": 4, "w": 12, "h": 4 }] } }""",
    };

    [Fact]
    public async Task Resolving_a_design_lists_its_script_blocks_and_the_frame_inlines_them_without_network()
    {
        await using var app = new OtomoAppFactory();
        var (client, local) = await LocalAsync(app);
        await WriteAsync(client, local, Files);

        var design = (await client.GetFromJsonAsync<HomeResolvedDesignDto>("/api/home/designs/resolve?ref=local/local%23ops", OtomoJson.Options, Ct))!;
        design.ScriptBlocks.Keys.ShouldBe(["script:radar"]);
        var radar = design.ScriptBlocks["script:radar"];
        radar.Ref.ShouldBe("local/local#radar");
        radar.Title.ShouldBe("Agent radar");
        radar.Data.ShouldBe(["agents", "delegations"]);
        radar.Intents.ShouldBe(["navigate"]);
        radar.Storage.ShouldBeTrue();
        radar.Background.ShouldBe("theme");
        radar.Assets.Keys.ShouldBe(["assets/ping.png"]);
        radar.FrameUrl.ShouldStartWith($"/api/home/blocks/{local}/");

        var response = await client.GetAsync(radar.FrameUrl, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        var policy = string.Join(";", response.Headers.GetValues("Content-Security-Policy"));
        policy.ShouldStartWith("sandbox allow-scripts;");
        policy.ShouldContain("connect-src 'none'");
        policy.ShouldContain("default-src 'none'");
        var html = await response.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("window, 'otomo'");
        html.ShouldContain("console.log('radar')");
        html.ShouldContain("<\\/script><img src=x>");
        html.ShouldContain("canvas { width: 100%; }");
        html.ShouldNotContain("cdn.example");
        html.ShouldNotContain("evil.example");
        html.ShouldNotContain("default-src *");
        html.ShouldNotContain("designs/x.js");
        html.ShouldContain("""<meta http-equiv="Content-Security-Policy" content="default-src 'none';""");
        html.IndexOf("Content-Security-Policy", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("console.log('radar')", StringComparison.Ordinal));

        (await client.GetAsync($"/api/home/blocks/{local}/{design.Version}/nope/frame", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Block_storage_is_per_instance_and_user_and_at_most_64_KB()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        const string Url = "/api/home/block-storage?instance=local/local%23ops/radar";

        var empty = (await client.GetFromJsonAsync<HomeBlockStorageDto>(Url, OtomoJson.Options, Ct))!;
        empty.Value.ShouldBeNull();

        (await client.PutAsJsonAsync(Url, new { value = new { visits = 3 } }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var stored = (await client.GetFromJsonAsync<HomeBlockStorageDto>(Url, OtomoJson.Options, Ct))!;
        stored.Value!.Value.GetProperty("visits").GetInt32().ShouldBe(3);
        (await client.GetFromJsonAsync<HomeBlockStorageDto>("/api/home/block-storage?instance=other", OtomoJson.Options, Ct))!.Value.ShouldBeNull();

        var big = new { value = new string('x', 65 * 1024) };
        await (await client.PutAsJsonAsync(Url, big, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "storage_too_large");
        await (await client.GetAsync("/api/home/block-storage?instance=" + new string('i', 201), Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_instance");

        (await client.PutAsJsonAsync(Url, new { value = (object?)null }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<HomeBlockStorageDto>(Url, OtomoJson.Options, Ct))!.Value.ShouldBeNull();
    }
}
