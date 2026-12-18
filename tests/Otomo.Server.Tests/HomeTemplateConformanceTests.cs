using System.Text.Json;
using AngleSharp.Html.Parser;
using Otomo.Server.Home;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-07: Fluid (the server's check) and liquidjs (the SPA) render a template to the same HTML. The fixtures are
/// in <c>web/src/lib/home/conformance/</c>; the SPA's <c>template-conformance.svelte.spec.ts</c> compares liquidjs with
/// the same expected files. Set <c>OTOMO_UPDATE_FIXTURES=1</c> to write the expected files from Fluid.
/// </summary>
public sealed class HomeTemplateConformanceTests
{
    private static readonly string Folder = Path.Combine(RepoPaths.Root, "web", "src", "lib", "home", "conformance");

    public static TheoryData<string> Templates()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(Folder, "*.liquid").Order(StringComparer.Ordinal))
        {
            data.Add(Path.GetFileNameWithoutExtension(file));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task Fluid_renders_the_fixture_as_expected(string name)
    {
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Folder, "data.json"), TestContext.Current.CancellationToken));
        using var options = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Folder, "options.json"), TestContext.Current.CancellationToken));
        var source = await File.ReadAllTextAsync(Path.Combine(Folder, name + ".liquid"), TestContext.Current.CancellationToken);

        var html = Normalize(await HomeTemplate.RenderAsync(source, data.RootElement, options.RootElement, TestContext.Current.CancellationToken));

        var expectedPath = Path.Combine(Folder, name + ".html");
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_FIXTURES") == "1")
        {
            await File.WriteAllTextAsync(expectedPath, html + "\n", TestContext.Current.CancellationToken);
        }
        html.ShouldBe((await File.ReadAllTextAsync(expectedPath, TestContext.Current.CancellationToken)).TrimEnd('\n'));
    }

    /// <summary>Parses the output as the body of a page and serializes it again, as the SPA's test does.</summary>
    private static string Normalize(string html)
    {
        using var document = new HtmlParser().ParseDocument("<!doctype html><body>" + html);
        return document.Body!.InnerHtml.Trim();
    }
}
