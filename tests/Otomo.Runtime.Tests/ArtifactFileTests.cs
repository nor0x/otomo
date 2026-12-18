using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Runtime.Artifacts;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>OT-03: paths to publish and tar archives from the sandbox are untrusted input.</summary>
public sealed class ArtifactFileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class MemoryBlobs : IBlobStore
    {
        public ConcurrentDictionary<string, byte[]> Blobs { get; } = new();

        public async Task<BlobRef> PutAsync(Stream content, CancellationToken ct)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            var hash = Convert.ToHexStringLower(SHA256.HashData(copy.ToArray()));
            Blobs[hash] = copy.ToArray();
            return new BlobRef(hash, copy.Length);
        }

        public Task<Stream> OpenReadAsync(string sha256, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(Blobs[sha256]));

        public Task<bool> ExistsAsync(string sha256, CancellationToken ct) => Task.FromResult(Blobs.ContainsKey(sha256));

        public Task DeleteAsync(string sha256, CancellationToken ct) => Task.FromResult(Blobs.TryRemove(sha256, out _));

        public async IAsyncEnumerable<BlobInfo> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var (hash, data) in Blobs)
            {
                yield return new BlobInfo(hash, data.Length, DateTimeOffset.UnixEpoch);
            }
        }
    }

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }
        buffer.Position = 0;
        return buffer;
    }

    private static PaxTarEntry File(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    private static PaxTarEntry File(string name, int size) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(new byte[size]) };

    [Theory]
    [InlineData("report.docx", "/home/agent/workspace/report.docx")]
    [InlineData("workspace/report.docx", "/home/agent/workspace/report.docx")]
    [InlineData("~/workspace/site/", "/home/agent/workspace/site")]
    [InlineData("./out/a.md", "/home/agent/workspace/out/a.md")]
    [InlineData("/home/agent/workspace/app", "/home/agent/workspace/app")]
    public void Paths_inside_the_workspace_are_accepted(string path, string expected) => ArtifactPaths.Resolve(path).ShouldBe(expected);

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("out/../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("/home/agent/.ssh/id_rsa")]
    [InlineData("/home/agent/workspace")]
    [InlineData("")]
    [InlineData("a//b")]
    [InlineData("a\\b")]
    [InlineData("~/.otomo/skills/x")]
    [InlineData("a\nb")]
    public void Paths_outside_the_workspace_are_refused(string path) =>
        Should.Throw<OtomoException>(() => ArtifactPaths.Resolve(path)).ErrorCode.ShouldBe("invalid_path");

    [Fact]
    public async Task Folders_keep_regular_files_and_skip_links_devices_and_excluded_folders()
    {
        var blobs = new MemoryBlobs();
        var collector = new ArtifactFileCollector(blobs, 1024 * 1024);
        await using var tar = Tar(
            new PaxTarEntry(TarEntryType.Directory, "./"),
            new PaxTarEntry(TarEntryType.Directory, "src/"),
            File("./index.html", "<h1>hi</h1>"),
            File("src/app.js", "console.log(1)"),
            File("node_modules/left-pad/index.js", "x"),
            File("src/.git/config", "x"),
            File("lib/__pycache__/a.pyc", "x"),
            File(".venv/bin/python", "x"),
            new PaxTarEntry(TarEntryType.SymbolicLink, "secrets") { LinkName = "/etc/shadow" },
            new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "/etc/passwd" },
            new PaxTarEntry(TarEntryType.CharacterDevice, "dev"),
            new PaxTarEntry(TarEntryType.Fifo, "pipe"));
        await collector.AddArchiveAsync(tar, "", Ct);

        collector.Files.Select(f => f.Path).Order(StringComparer.Ordinal).ShouldBe(["index.html", "src/app.js"]);
        collector.Files.Single(f => f.Path == "index.html").MimeType.ShouldBe("text/html");
        collector.Skipped.ShouldBe(8);
        blobs.Blobs.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData("/etc/cron.d/evil")]
    [InlineData("a\\..\\b")]
    [InlineData("c:/windows/evil")]
    public async Task An_unsafe_entry_name_rejects_the_whole_archive(string name)
    {
        var collector = new ArtifactFileCollector(new MemoryBlobs(), 1024 * 1024);
        await using var tar = Tar(File("ok.txt", "fine"), File(name, "evil"));
        var error = await Should.ThrowAsync<OtomoException>(() => collector.AddArchiveAsync(tar, "", Ct));
        error.ErrorCode.ShouldBe("unsafe_archive");
    }

    [Fact]
    public async Task Size_file_count_entry_count_and_raw_size_are_capped()
    {
        await using (var big = Tar(File("a.bin", 600), File("b.bin", 600)))
        {
            (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1000).AddArchiveAsync(big, "", Ct)))
                .ErrorCode.ShouldBe("artifact_too_large");
        }
        await using (var many = Tar([.. Enumerable.Range(0, 4).Select(i => File($"f{i}.txt", "x"))]))
        {
            (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1000, maxFiles: 3).AddArchiveAsync(many, "", Ct)))
                .ErrorCode.ShouldBe("too_many_files");
        }
        // Excluded entries do not count as files, but they cannot be used as a bomb either.
        await using (var entries = Tar([.. Enumerable.Range(0, 50).Select(i => File($"node_modules/f{i}.js", "x"))]))
        {
            (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1000, maxEntries: 20).AddArchiveAsync(entries, "", Ct)))
                .ErrorCode.ShouldBe("archive_too_large");
        }
        await using (var raw = Tar(File("node_modules/huge.bin", 200_000)))
        {
            (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1000, maxRawBytes: 50_000).AddArchiveAsync(raw, "", Ct)))
                .ErrorCode.ShouldBe("archive_too_large");
        }
    }

    [Fact]
    public async Task A_broken_archive_and_duplicate_names_are_refused()
    {
        await using (var garbage = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 2048))))
        {
            (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1_000_000).AddArchiveAsync(garbage, "", Ct)))
                .ErrorCode.ShouldBe("unsafe_archive");
        }
        await using var dup = Tar(File("a.txt", "1"), File("./a.txt", "2"));
        (await Should.ThrowAsync<OtomoException>(() => new ArtifactFileCollector(new MemoryBlobs(), 1_000_000).AddArchiveAsync(dup, "", Ct)))
            .ErrorCode.ShouldBe("duplicate_path");
    }

    [Fact]
    public void Arguments_are_checked()
    {
        static string Code(string json) =>
            Should.Throw<OtomoException>(() => ArtifactPublisher.Parse(System.Text.Json.JsonElement.Parse(json))).Message;

        Code("""{ "kind": "docx", "paths": ["a.docx"] }""").ShouldContain("title");
        Code("""{ "title": "x", "kind": "spreadsheet", "paths": ["a"] }""").ShouldContain("kind must be one of");
        Code("""{ "title": "x", "kind": "markdown" }""").ShouldContain("either paths");
        Code("""{ "title": "x", "kind": "markdown", "paths": ["a.md"], "content": "# a" }""").ShouldContain("either paths");
        Code("""{ "title": "x", "kind": "docx", "content": "text" }""").ShouldContain("write them in the sandbox");
        Code("""{ "title": "x", "kind": "json", "content": "{ nope" }""").ShouldContain("valid JSON");
        Code("""{ "title": "x", "kind": "html", "content": "<p>", "artifactId": "nope" }""").ShouldContain("artifactId");
        var ok = ArtifactPublisher.Parse(System.Text.Json.JsonElement.Parse("""{ "title": " Q3 ", "kind": "Docx", "paths": ["workspace/r.docx"], "description": "draft" }"""));
        (ok.Title, ok.Kind, ok.Paths.Single(), ok.Description).ShouldBe(("Q3", Core.OutputKind.Docx, "workspace/r.docx", "draft"));
    }
}
