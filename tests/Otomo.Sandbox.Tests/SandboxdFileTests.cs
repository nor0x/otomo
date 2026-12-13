using System.Formats.Tar;
using System.Net;
using System.Text;
using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-03: the files API, ripgrep search and tar archives with traversal protection.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdFileTests : IAsyncLifetime
{
    private SandboxdProcess _sbd = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _sbd = await SandboxdProcess.StartAsync(ct: Ct);

    public async ValueTask DisposeAsync() => await _sbd.DisposeAsync();

    private string W(string relative) => Path.Combine(_sbd.Workspace, relative);

    private async Task<SandboxdError> ErrorAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.ShouldBe(status);
        return (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SandboxdError, Ct))!;
    }

    private async Task PutAsync(string path, string content, string? mode = null)
    {
        using var body = new StringContent(content);
        var response = await _sbd.Client.PutAsync($"v1/files/content?path={Uri.EscapeDataString(path)}" + (mode is null ? "" : "&mode=" + mode), body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Put_creates_parents_and_get_reads_ranges_with_total_size()
    {
        await PutAsync("a/b/c.txt", "0123456789", "0600");
        File.ReadAllText(W("a/b/c.txt")).ShouldBe("0123456789");
        File.GetUnixFileMode(W("a/b/c.txt")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var response = await _sbd.Client.GetAsync("v1/files/content?path=a/b/c.txt&offset=2&limit=5", Ct);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe("23456");
        response.Headers.GetValues(SandboxdApi.TotalSizeHeader).Single().ShouldBe("10");

        // Absolute paths work too; sandboxd does not restrict paths.
        (await _sbd.Client.GetStringAsync($"v1/files/content?path={Uri.EscapeDataString(W("a/b/c.txt"))}", Ct)).ShouldBe("0123456789");
        (await ErrorAsync(await _sbd.Client.GetAsync("v1/files/content?path=nope.txt", Ct), HttpStatusCode.NotFound)).ErrorCode.ShouldBe("file_not_found");
        (await ErrorAsync(await _sbd.Client.GetAsync("v1/files/content?path=a", Ct), HttpStatusCode.BadRequest)).ErrorCode.ShouldBe("is_directory");
    }

    [Fact]
    public async Task Stat_reports_type_size_and_mode()
    {
        await PutAsync("s/file.sh", "#!/bin/sh\n", "0755");
        File.CreateSymbolicLink(W("s/link"), "file.sh");
        var file = await _sbd.Client.GetFromJsonAsync("v1/files/stat?path=s/file.sh", SandboxdJsonContext.Default.FileStat, Ct);
        file!.Type.ShouldBe(FileTypes.File);
        file.Size.ShouldBe(10);
        file.Mode.ShouldBe("0755");
        file.Path.ShouldBe(W("s/file.sh"));
        (await _sbd.Client.GetFromJsonAsync("v1/files/stat?path=s", SandboxdJsonContext.Default.FileStat, Ct))!.Type.ShouldBe(FileTypes.Dir);
        (await _sbd.Client.GetFromJsonAsync("v1/files/stat?path=s/link", SandboxdJsonContext.Default.FileStat, Ct))!.Type.ShouldBe(FileTypes.Symlink);
        (await _sbd.Client.GetAsync("v1/files/stat?path=s/none", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_honors_depth_and_glob()
    {
        await PutAsync("l/one.md", "1");
        await PutAsync("l/two.txt", "2");
        await PutAsync("l/deep/three.md", "3");
        await PutAsync("l/deep/deeper/four.md", "4");

        var flat = await _sbd.Client.GetFromJsonAsync("v1/files/list?path=l", SandboxdJsonContext.Default.FileStatArray, Ct);
        flat!.Select(f => Path.GetFileName(f.Path)).ShouldBe(["deep", "one.md", "two.txt"]);

        var deep = await _sbd.Client.GetFromJsonAsync("v1/files/list?path=l&depth=3&glob=*.md", SandboxdJsonContext.Default.FileStatArray, Ct);
        deep!.Select(f => Path.GetRelativePath(W("l"), f.Path)).ShouldBe(["deep/deeper/four.md", "deep/three.md", "one.md"], ignoreOrder: true);

        var pathGlob = await _sbd.Client.GetFromJsonAsync("v1/files/list?path=l&depth=3&glob=deep/**/*.md", SandboxdJsonContext.Default.FileStatArray, Ct);
        pathGlob!.Select(f => Path.GetFileName(f.Path)).ShouldBe(["four.md", "three.md"], ignoreOrder: true);

        var response = await _sbd.Client.GetAsync("v1/files/list?path=l", Ct);
        response.Headers.GetValues(SandboxdApi.TruncatedHeader).Single().ShouldBe("false");
    }

    [Fact]
    public async Task List_stops_at_5000_entries()
    {
        Directory.CreateDirectory(W("many"));
        for (var i = 0; i < 5005; i++)
        {
            await File.WriteAllTextAsync(W($"many/f{i:D5}"), "", Ct);
        }
        var response = await _sbd.Client.GetAsync("v1/files/list?path=many", Ct);
        response.Headers.GetValues(SandboxdApi.TruncatedHeader).Single().ShouldBe("true");
        (await response.Content.ReadFromJsonAsync(SandboxdJsonContext.Default.FileStatArray, Ct))!.Length.ShouldBe(5000);
    }

    [Fact]
    public async Task Edit_replaces_unique_text_and_reports_not_found_and_ambiguous()
    {
        await PutAsync("e.txt", "alpha beta alpha gamma", "0640");

        async Task<HttpResponseMessage> Edit(string oldText, string newText, bool all = false) =>
            await _sbd.Client.PostAsJsonAsync("v1/files/edit", new EditRequest("e.txt", oldText, newText, all), SandboxdJsonContext.Default.EditRequest, Ct);

        (await (await Edit("beta", "BETA")).Content.ReadFromJsonAsync(SandboxdJsonContext.Default.EditResult, Ct))!.Replacements.ShouldBe(1);
        (await ErrorAsync(await Edit("alpha", "x"), HttpStatusCode.Conflict)).ErrorCode.ShouldBe("ambiguous");
        (await ErrorAsync(await Edit("delta", "x"), HttpStatusCode.Conflict)).ErrorCode.ShouldBe("not_found");
        (await (await Edit("alpha", "ALPHA", all: true)).Content.ReadFromJsonAsync(SandboxdJsonContext.Default.EditResult, Ct))!.Replacements.ShouldBe(2);
        File.ReadAllText(W("e.txt")).ShouldBe("ALPHA BETA ALPHA gamma");
        File.GetUnixFileMode(W("e.txt")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    }

    [Fact]
    public async Task Delete_needs_recursive_for_non_empty_folders()
    {
        await PutAsync("d/x/y.txt", "y");
        (await ErrorAsync(await _sbd.Client.DeleteAsync("v1/files?path=d", Ct), HttpStatusCode.Conflict)).ErrorCode.ShouldBe("directory_not_empty");
        (await _sbd.Client.DeleteAsync("v1/files?path=d/x/y.txt", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        File.Exists(W("d/x/y.txt")).ShouldBeFalse();
        (await _sbd.Client.DeleteAsync("v1/files?path=d&recursive=true", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        Directory.Exists(W("d")).ShouldBeFalse();
        (await _sbd.Client.DeleteAsync("v1/files?path=d", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Search_uses_ripgrep_with_glob_case_and_limits()
    {
        await PutAsync("src/a.cs", "class Alpha {}\n// TODO: alpha\n");
        await PutAsync("src/b.md", "Alpha in docs\n");

        async Task<SearchResult> Search(SearchRequest request) =>
            (await (await _sbd.Client.PostAsJsonAsync("v1/files/search", request, SandboxdJsonContext.Default.SearchRequest, Ct))
                .Content.ReadFromJsonAsync(SandboxdJsonContext.Default.SearchResult, Ct))!;

        var all = await Search(new SearchRequest { Pattern = "alpha", Path = "src", CaseSensitive = false });
        all.Matches.Length.ShouldBe(3);
        all.Truncated.ShouldBeFalse();
        all.Matches.ShouldContain(m => m.Path == W("src/a.cs") && m.Line == 2 && m.Text == "// TODO: alpha");

        (await Search(new SearchRequest { Pattern = "alpha", Path = "src", CaseSensitive = true })).Matches.Length.ShouldBe(1);
        (await Search(new SearchRequest { Pattern = "Alpha", Path = "src", Glob = "*.md" })).Matches.Single().Path.ShouldBe(W("src/b.md"));

        var limited = await Search(new SearchRequest { Pattern = "alpha", Path = "src", CaseSensitive = false, MaxResults = 2 });
        limited.Matches.Length.ShouldBe(2);
        limited.Truncated.ShouldBeTrue();

        var bad = await _sbd.Client.PostAsJsonAsync("v1/files/search", new SearchRequest { Pattern = "(", Path = "src" }, SandboxdJsonContext.Default.SearchRequest, Ct);
        (await ErrorAsync(bad, HttpStatusCode.BadRequest)).ErrorCode.ShouldBe("search_failed");
    }

    [Fact]
    public async Task Archive_round_trips_a_folder()
    {
        await PutAsync("proj/readme.md", "hi");
        await PutAsync("proj/bin/run.sh", "#!/bin/sh\necho run\n", "0755");

        var tar = await _sbd.Client.GetByteArrayAsync("v1/files/archive?path=proj", Ct);
        using var upload = new ByteArrayContent(tar);
        (await _sbd.Client.PutAsync("v1/files/archive?path=copy", upload, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        File.ReadAllText(W("copy/readme.md")).ShouldBe("hi");
        File.ReadAllText(W("copy/bin/run.sh")).ShouldBe("#!/bin/sh\necho run\n");
        File.GetUnixFileMode(W("copy/bin/run.sh")).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue();

        var single = await _sbd.Client.GetByteArrayAsync("v1/files/archive?path=proj/readme.md", Ct);
        await using var reader = new TarReader(new MemoryStream(single));
        (await reader.GetNextEntryAsync(cancellationToken: Ct))!.Name.ShouldBe("readme.md");
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("ok/../../x")]
    [InlineData("/etc/x")]
    public async Task Archive_entries_escaping_the_destination_are_rejected(string name)
    {
        var tar = Tar(("fine.txt", TarEntryType.RegularFile, null), (name, TarEntryType.RegularFile, null));
        using var upload = new ByteArrayContent(tar);
        var error = await ErrorAsync(await _sbd.Client.PutAsync("v1/files/archive?path=target", upload, Ct), HttpStatusCode.BadRequest);
        error.ErrorCode.ShouldBe("archive_entry_outside_path");

        // Nothing is extracted, not even the valid entry before it.
        Directory.Exists(W("target")).ShouldBeFalse();
        File.Exists(Path.Combine(_sbd.Workspace, "x")).ShouldBeFalse();
        File.Exists(Path.Combine(_sbd.Home, "x")).ShouldBeFalse();
    }

    [Fact]
    public async Task Archive_links_pointing_outside_are_rejected()
    {
        var tar = Tar(("evil", TarEntryType.SymbolicLink, "../../outside"));
        using var upload = new ByteArrayContent(tar);
        (await ErrorAsync(await _sbd.Client.PutAsync("v1/files/archive?path=target", upload, Ct), HttpStatusCode.BadRequest))
            .ErrorCode.ShouldBe("archive_entry_outside_path");

        var inside = Tar(("data.txt", TarEntryType.RegularFile, null), ("alias", TarEntryType.SymbolicLink, "data.txt"));
        using var ok = new ByteArrayContent(inside);
        (await _sbd.Client.PutAsync("v1/files/archive?path=target", ok, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        new FileInfo(W("target/alias")).LinkTarget.ShouldBe("data.txt");
    }

    private static byte[] Tar(params (string Name, TarEntryType Type, string? Link)[] entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, type, link) in entries)
            {
                var entry = new PaxTarEntry(type, name);
                if (link is not null)
                {
                    entry.LinkName = link;
                }
                else
                {
                    entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes("content of " + name));
                }
                writer.WriteEntry(entry);
            }
        }
        return stream.ToArray();
    }
}
