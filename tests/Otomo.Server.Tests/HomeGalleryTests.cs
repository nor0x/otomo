using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Home;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-13: the gallery. The server reads the configured indexes (checking every entry), keeps them an hour,
/// serves previews through its own URL, and installs an entry as a URL import that must match the entry's SHA-256.
/// </summary>
public sealed class HomeGalleryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string IndexUrl = "https://gallery.example/index.json";
    private const string ZipUrl = "https://gallery.example/packs/aurora-1.0.0.otomo-pack.zip";
    private const string PreviewUrl = "https://cdn.example/aurora/wall.png";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static byte[] AuroraZip(string version)
    {
        var files = new Dictionary<string, string>
        {
            ["pack.json"] = $$"""
                {
                  "schema": "otomo.pack/v1", "name": "aurora", "title": "Aurora", "version": "{{version}}",
                  "author": { "id": "ana" }, "homeApi": 1,
                  "themes": [{ "name": "aurora", "file": "themes/aurora.json" }],
                  "designs": [{ "name": "wall", "title": "Wall", "file": "designs/wall.json" }]
                }
                """,
            ["themes/aurora.json"] = """{ "title": "Aurora", "scheme": "dark", "tokens": { "primary": "#33ffcc" } }""",
            ["designs/wall.json"] = """{ "title": "Wall", "theme": "aurora", "layout": { "kind": "grid", "blocks": [] } }""",
        };
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Index(string sha, string version = "1.0.0") => $$"""
        {
          "schema": "otomo.gallery/v1", "title": "Fixture packs",
          "packs": [
            {
              "key": "ana/aurora", "title": "Aurora", "version": "{{version}}", "description": "Northern lights.",
              "author": { "id": "ana", "name": "Ana", "url": "javascript:alert(1)" }, "tags": ["Dark", "calm"],
              "homeApi": 1, "url": "{{ZipUrl}}", "sha256": "{{sha}}",
              "previews": ["{{PreviewUrl}}", "http://cdn.example/plain.png"], "designs": ["Wall"], "blocks": [],
              "updatedAt": "2026-12-01T00:00:00Z"
            },
            { "key": "bo/future", "title": "Future", "version": "2.0.0", "author": { "id": "bo" }, "homeApi": 9,
              "url": "https://gallery.example/future.zip", "sha256": "{{new string('a', 64)}}", "tags": ["calm"] },
            { "key": "local/local", "title": "Sneaky", "version": "1.0.0", "author": { "id": "x" }, "url": "https://x.example/a.zip", "sha256": "{{new string('b', 64)}}" },
            { "key": "eve/bad", "title": "No hash", "version": "1.0.0", "author": { "id": "eve" }, "url": "https://x.example/b.zip" },
            { "key": "eve/plain", "title": "Plain URL", "version": "1.0.0", "author": { "id": "eve" }, "url": "http://x.example/c.zip", "sha256": "{{new string('c', 64)}}" }
          ]
        }
        """;

    private sealed class FakeFetcher : IHomePackFetcher
    {
        public Dictionary<string, byte[]> Responses { get; } = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add(uri.ToString());
            }
            return Task.FromResult(Responses.TryGetValue(uri.ToString(), out var body)
                ? new FetchedContent(uri, 200, "application/octet-stream", null, body)
                : new FetchedContent(uri, 404, "text/plain", null, []));
        }

        public int Count(string url)
        {
            lock (Requests)
            {
                return Requests.Count(r => r == url);
            }
        }
    }

    private static OtomoAppFactory WithGallery(FakeFetcher fetcher)
    {
        var app = Create(new ScriptedModels());
        app.Settings["Otomo:Home:GalleryIndexes:0"] = IndexUrl;
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IHomePackFetcher>(fetcher);
        };
        return app;
    }

    [Fact]
    public async Task Lists_checked_entries_serves_previews_and_installs_with_the_entrys_hash()
    {
        var zip = AuroraZip("1.0.0");
        var fetcher = new FakeFetcher();
        fetcher.Responses[IndexUrl] = Encoding.UTF8.GetBytes(Index(Sha(zip)));
        fetcher.Responses[ZipUrl] = zip;
        fetcher.Responses[PreviewUrl] = Png;
        await using var app = WithGallery(fetcher);
        var client = await app.AuthenticatedClientAsync();

        var gallery = (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!;
        gallery.Indexes.ShouldHaveSingleItem().ShouldBe(new HomeGalleryIndexDto(IndexUrl, "Fixture packs", 2, null));
        gallery.Items.Select(i => i.Key).ShouldBe(["ana/aurora", "bo/future"]); // reserved key, no hash and http dropped
        var aurora = gallery.Items[0];
        aurora.Tags.ShouldBe(["dark", "calm"]);
        aurora.Author.ShouldBe(new HomeGalleryAuthorDto("ana", "Ana", null)); // not https: dropped
        aurora.Supported.ShouldBeTrue();
        aurora.InstalledVersion.ShouldBeNull();
        aurora.Previews.ShouldBe([HomeGallery.PreviewPath(PreviewUrl)]); // the server's URL; the http one is dropped
        aurora.Previews[0].ShouldNotContain("cdn.example");
        gallery.Items[1].Supported.ShouldBeFalse(); // needs homeApi 9
        gallery.Tags.ShouldBe(["calm", "dark"]);

        // Search and tag filters.
        (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery?q=northern", OtomoJson.Options, Ct))!.Items.Select(i => i.Key).ShouldBe(["ana/aurora"]);
        (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery?tag=calm&limit=1", OtomoJson.Options, Ct))!
            .ShouldSatisfyAllConditions(p => p.Items.Count.ShouldBe(1), p => p.NextCursor.ShouldNotBeNull());
        await (await client.GetAsync("/api/home/gallery?cursor=nope!", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cursor");

        // Previews come through the server, only for URLs an entry lists.
        var preview = await client.GetAsync(aurora.Previews[0], Ct);
        preview.StatusCode.ShouldBe(HttpStatusCode.OK);
        preview.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        (await preview.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Png);
        await (await client.GetAsync($"/api/home/gallery/previews/{new string('0', 64)}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "preview_not_found");

        // Install: a dry run first, then the pack with the gallery as its source.
        var dry = await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = IndexUrl, key = "ana/aurora", dryRun = true }, Ct);
        dry.StatusCode.ShouldBe(HttpStatusCode.OK, await dry.Content.ReadAsStringAsync(Ct));
        var installed = await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = IndexUrl, key = "ana/aurora" }, Ct);
        installed.StatusCode.ShouldBe(HttpStatusCode.Created, await installed.Content.ReadAsStringAsync(Ct));
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Otomo.Persistence.OtomoDbContext>();
            var row = await db.HomePacks.IgnoreQueryFilters().SingleAsync(p => p.Key == "ana/aurora", Ct);
            row.Source.ShouldBe(new HomePackSource("gallery", ZipUrl, IndexUrl, Sha(zip)));
        }
        (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!.Items[0].InstalledVersion.ShouldBe("1.0.0");

        // Unknown indexes and entries.
        await (await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = "https://other.example/i.json", key = "ana/aurora" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "unknown_gallery");
        await (await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = IndexUrl, key = "ana/none" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "gallery_entry_not_found");

        // The index was read once (cached), and nothing fetched the http URLs.
        fetcher.Count(IndexUrl).ShouldBe(1);
        fetcher.Requests.ShouldNotContain(r => r.StartsWith("http:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_zip_that_does_not_match_the_entrys_hash_is_refused()
    {
        var zip = AuroraZip("1.0.0");
        var fetcher = new FakeFetcher();
        fetcher.Responses[IndexUrl] = Encoding.UTF8.GetBytes(Index(new string('d', 64)));
        fetcher.Responses[ZipUrl] = zip;
        await using var app = WithGallery(fetcher);
        var client = await app.AuthenticatedClientAsync();

        await (await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = IndexUrl, key = "ana/aurora", dryRun = true }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "checksum_mismatch");
    }

    [Fact]
    public async Task The_index_is_read_again_after_an_hour_and_a_newer_entry_is_an_update()
    {
        var zip = AuroraZip("1.0.0");
        var newer = AuroraZip("1.1.0");
        var fetcher = new FakeFetcher();
        fetcher.Responses[IndexUrl] = Encoding.UTF8.GetBytes(Index(Sha(zip)));
        fetcher.Responses[ZipUrl] = zip;
        await using var app = WithGallery(fetcher);
        var client = await app.AuthenticatedClientAsync();
        (await client.PostAsJsonAsync("/api/home/gallery/install", new { indexUrl = IndexUrl, key = "ana/aurora" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var packId = (await client.GetFromJsonAsync<Otomo.Server.Api.CursorPage<HomePackSummaryDto>>("/api/home/packs", OtomoJson.Options, Ct))!
            .Items.Single(p => p.Key == "ana/aurora").Id;

        // The gallery publishes 1.1.0; within the hour the cached index still says 1.0.0.
        fetcher.Responses[IndexUrl] = Encoding.UTF8.GetBytes(Index(Sha(newer), "1.1.0"));
        fetcher.Responses[ZipUrl] = newer;
        app.Clock.Advance(TimeSpan.FromMinutes(59));
        (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!.Items[0].Version.ShouldBe("1.0.0");

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        var entry = (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!.Items[0];
        entry.ShouldSatisfyAllConditions(e => e.Version.ShouldBe("1.1.0"), e => e.InstalledVersion.ShouldBe("1.0.0"), e => e.UpdateAvailable.ShouldBeTrue());
        fetcher.Count(IndexUrl).ShouldBe(2);

        // "Check for updates" of a gallery pack reads the index, not the old zip.
        var check = await client.PostAsync($"/api/home/packs/{packId}/check-update", null, Ct);
        var update = (await check.Content.ReadFromJsonAsync<HomePackUpdateDto>(OtomoJson.Options, Ct))!;
        update.ShouldBe(new HomePackUpdateDto("1.0.0", "1.1.0", true));
        fetcher.Count(ZipUrl).ShouldBe(1);

        // A failed read keeps the last good entries.
        fetcher.Responses.Remove(IndexUrl);
        app.Clock.Advance(TimeSpan.FromHours(2));
        var gallery = (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!;
        gallery.Items.Count.ShouldBe(2);
        gallery.Indexes[0].Error.ShouldNotBeNull();
    }

    [Fact]
    public void An_index_that_is_not_a_gallery_document_has_no_entries()
    {
        using var document = JsonDocument.Parse("""{ "schema": "otomo.pack/v1", "packs": [] }""");
        var index = HomeGallery.Parse(IndexUrl, document.RootElement, DateTimeOffset.UnixEpoch);
        index.Entries.ShouldBeEmpty();
        index.Error.ShouldNotBeNull();
        HomeGallery.ImageType("<svg xmlns='http://www.w3.org/2000/svg'/>"u8).ShouldBeNull();
        HomeGallery.ImageType("GIF89a...."u8).ShouldBe("image/gif");
    }

    [Fact]
    public async Task Without_indexes_the_gallery_is_empty_and_reads_nothing()
    {
        var fetcher = new FakeFetcher();
        var app = Create(new ScriptedModels());
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IHomePackFetcher>(fetcher);
        };
        await using (app)
        {
            var client = await app.AuthenticatedClientAsync();
            var gallery = (await client.GetFromJsonAsync<HomeGalleryDto>("/api/home/gallery", OtomoJson.Options, Ct))!;
            gallery.Indexes.ShouldBeEmpty();
            gallery.Items.ShouldBeEmpty();
            fetcher.Requests.ShouldBeEmpty();
        }
    }
}
