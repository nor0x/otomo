using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public sealed class BundledSpaFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("otomo-spa-").FullName;
    private readonly string _root;
    private readonly BundledSpaFiles _files;

    public BundledSpaFilesTests()
    {
        _root = Path.Combine(_dir, "wwwroot");
        Directory.CreateDirectory(Path.Combine(_root, "_app", "immutable"));
        File.WriteAllText(Path.Combine(_root, "index.html"), "<!doctype html>");
        File.WriteAllText(Path.Combine(_root, "_app", "immutable", "start.js"), "export {}");
        File.WriteAllText(Path.Combine(_root, "robots.txt"), "");
        Directory.CreateDirectory(Path.Combine(_root, "_dev", "bridge-contract"));
        File.WriteAllText(Path.Combine(_root, "_dev", "bridge-contract", "index.html"), "<!doctype html>");
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "outside");
        _files = new BundledSpaFiles(_root, "app://0.0.0.1");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("app://0.0.0.1/")]
    [InlineData("app://0.0.0.1")]
    [InlineData("app://0.0.0.1/index.html")]
    [InlineData("app://0.0.0.1/?x=1#y")]
    public void The_root_is_index_html_with_the_csp_flag(string url)
    {
        var file = _files.Resolve(url).ShouldNotBeNull();
        file.FilePath.ShouldBe(Path.Combine(_root, "index.html"));
        file.ContentType.ShouldBe("text/html; charset=utf-8");
        file.IsIndex.ShouldBeTrue();
        file.IsDocument.ShouldBeTrue();
    }

    [Fact]
    public void Files_of_the_bundle_are_served_with_their_type()
    {
        var file = _files.Resolve("app://0.0.0.1/_app/immutable/start.js?v=1").ShouldNotBeNull();
        file.FilePath.ShouldBe(Path.Combine(_root, "_app", "immutable", "start.js"));
        file.ContentType.ShouldBe("text/javascript; charset=utf-8");
        file.IsIndex.ShouldBeFalse();
        file.IsDocument.ShouldBeFalse();
        _files.Resolve("app://0.0.0.1/robots.txt").ShouldNotBeNull().ContentType.ShouldBe("text/plain; charset=utf-8");
    }

    [Fact]
    public void Other_html_files_are_documents_that_get_the_csp_too()
    {
        var file = _files.Resolve("app://0.0.0.1/_dev/bridge-contract/index.html?all=1").ShouldNotBeNull();
        file.FilePath.ShouldBe(Path.Combine(_root, "_dev", "bridge-contract", "index.html"));
        file.IsIndex.ShouldBeFalse();
        file.IsDocument.ShouldBeTrue();
    }

    [Theory]
    [InlineData("app://0.0.0.1/agents")]
    [InlineData("app://0.0.0.1/agents/0193/threads/new")]
    [InlineData("app://0.0.0.1/_app/")]
    public void Routes_without_an_extension_fall_back_to_index_html(string url) =>
        _files.Resolve(url).ShouldNotBeNull().IsIndex.ShouldBeTrue();

    [Theory]
    [InlineData("app://0.0.0.1/missing.js")]
    [InlineData("app://0.0.0.1/../secret.txt")]
    [InlineData("app://0.0.0.1/%2e%2e/secret.txt")]
    [InlineData("app://0.0.0.1/_app/%2e%2e%2f%2e%2e%2fsecret.txt")]
    [InlineData("app://0.0.0.1/..%5Csecret.txt")]
    [InlineData("app://0.0.0.1/index.html%00.js")]
    [InlineData("app://0.0.0.2/index.html")]
    [InlineData("app://example.com/")]
    [InlineData("https://0.0.0.1/")]
    [InlineData("blob:app://0.0.0.1/0b5f")]
    [InlineData("not a url")]
    public void Other_hosts_missing_files_and_paths_outside_the_bundle_are_refused(string url) =>
        _files.Resolve(url).ShouldBeNull();

    [Fact]
    public void Dot_segments_the_url_parser_removes_stay_inside_the_bundle() =>
        // Uri turns /%2e%2e/%2e%2e/etc into /etc, an SPA route.
        _files.Resolve("app://0.0.0.1/%2e%2e/%2e%2e/etc").ShouldNotBeNull().FilePath.ShouldBe(Path.Combine(_root, "index.html"));
}
