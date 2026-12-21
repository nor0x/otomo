using System.Xml.Linq;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>Enforces the project dependency rules of spec 00 §3: nothing may reference "up".</summary>
public sealed class ProjectReferenceRulesTests
{
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["Otomo.Core"] = [],
        ["Otomo.Durable"] = [],
        ["Otomo.Durable.EntityFrameworkCore"] = ["Otomo.Durable"],
        ["Otomo.Persistence"] = ["Otomo.Core", "Otomo.Durable.EntityFrameworkCore"],
        ["Otomo.Persistence.Sqlite"] = ["Otomo.Persistence"],
        ["Otomo.Persistence.Postgres"] = ["Otomo.Persistence"],
        ["Otomo.Providers"] = ["Otomo.Core"],
        ["Otomo.Sandbox"] = ["Otomo.Core"],
        ["Otomo.Knowledge"] = ["Otomo.Core", "Otomo.Providers"],
        ["Otomo.Mcp"] = ["Otomo.Core", "Otomo.Sandbox"],
        // OpenUI Lang (spec 27 §5.3): BCL and System.Text.Json only.
        ["Otomo.OpenUi"] = [],
        ["Otomo.Runtime"] = ["Otomo.Core", "Otomo.Durable", "Otomo.Providers", "Otomo.Sandbox", "Otomo.Knowledge", "Otomo.Mcp", "Otomo.OpenUi"],
        ["Otomo.ExternalHarness"] = ["Otomo.Runtime"],
        // Speech to text (spec 28): WAV, local Whisper models and engine, the transcriber.
        ["Otomo.Speech"] = ["Otomo.Core", "Otomo.Providers"],
        ["Otomo.Server"] = ["Otomo.Persistence", "Otomo.Persistence.Sqlite", "Otomo.Persistence.Postgres", "Otomo.Runtime", "Otomo.ExternalHarness", "Otomo.OpenUi", "Otomo.Speech"],
        ["Otomo.Server.Host"] = ["Otomo.Server"],
        ["Otomo.Sandboxd"] = [],
        // Native apps (spec 21 §5.1): the heads share Otomo.App.Shared and nothing else (D2: the desktop bundles the
        // otomo-server binary, NA-06, and never references the server's projects).
        ["Otomo.App.Shared"] = [],
        ["Otomo.App"] = ["Otomo.App.Shared"],
        ["Otomo.App.MacOS"] = ["Otomo.App.Shared"],
        ["Otomo.App.Linux"] = ["Otomo.App.Shared"],
    };

    private static readonly string[] AppProjects = ["Otomo.App.Shared", "Otomo.App", "Otomo.App.MacOS", "Otomo.App.Linux"];

    // Builds Otomo.App.Shared, so it runs BuildSpa (npm) and lives with the apps (spec 21 §9.1).
    private const string AppTestProject = "Otomo.App.Shared.Tests";

    public static TheoryData<string> SourceProjects()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoPaths.Root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            data.Add(Path.GetFileNameWithoutExtension(file));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SourceProjects))]
    public void Project_references_only_allowed_projects(string project)
    {
        Allowed.ShouldContainKey(project, $"{project} is not listed in the dependency rules (spec 00 §3)");

        var path = Directory.EnumerateFiles(Path.Combine(RepoPaths.Root, "src"), project + ".csproj", SearchOption.AllDirectories).Single();
        var references = XDocument.Load(path)
            .Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value))
            .ToList();

        references.Except(Allowed[project]).ShouldBeEmpty($"{project} references projects it may not use");
    }

    [Fact]
    public void Core_only_depends_on_abstractions()
    {
        var path = Path.Combine(RepoPaths.Root, "src", "Otomo.Core", "Otomo.Core.csproj");
        var packages = XDocument.Load(path).Descendants("PackageReference").Select(e => e.Attribute("Include")!.Value);
        packages.ShouldBeSubsetOf(["Microsoft.Extensions.AI.Abstractions", "Microsoft.Extensions.Identity.Stores"]);
    }

    [Fact]
    public void App_projects_and_server_projects_do_not_reference_each_other()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoPaths.Root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var project = Path.GetFileNameWithoutExtension(file);
            var references = XDocument.Load(file)
                .Descendants("ProjectReference")
                .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value));

            if (AppProjects.Contains(project))
            {
                references.ShouldBeSubsetOf(AppProjects, $"{project} may only reference app projects (D2)");
            }
            else
            {
                references.Intersect(AppProjects).ShouldBeEmpty($"{project} references an app project");
            }
        }
    }

    [Fact]
    public void App_build_files_imported_by_the_heads_reference_no_project()
    {
        // Otomo.App.Heads.props, BuildSpa.targets and BundleServer.targets are imported into every head: a reference
        // there would bypass the check above. The server is bundled as a published binary (D2, spec 21 NA-06).
        var files = Directory.EnumerateFiles(Path.Combine(RepoPaths.Root, "src", "Otomo.App.Shared"), "*.*")
            .Where(f => f.EndsWith(".props", StringComparison.Ordinal) || f.EndsWith(".targets", StringComparison.Ordinal))
            .ToList();
        files.ShouldNotBeEmpty();
        foreach (var file in files)
        {
            XDocument.Load(file).Descendants("ProjectReference").ShouldBeEmpty($"{Path.GetFileName(file)} references a project");
        }
    }

    [Fact]
    public void Apps_have_their_own_solution()
    {
        // otomo.slnx must build without MAUI workloads and without npm; otomo.apps.slnx holds the apps (spec 21 §9.1).
        static IEnumerable<string> Projects(string solution) => XDocument.Load(Path.Combine(RepoPaths.Root, solution))
            .Descendants("Project")
            .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Path")!.Value));

        Projects("otomo.slnx").Intersect([.. AppProjects, AppTestProject]).ShouldBeEmpty();
        Projects("otomo.apps.slnx").ShouldBe([.. AppProjects, AppTestProject], ignoreOrder: true);
    }

    [Fact]
    public void Durable_does_not_know_the_otomo_domain()
    {
        var path = Path.Combine(RepoPaths.Root, "src", "Otomo.Durable", "Otomo.Durable.csproj");
        XDocument.Load(path).Descendants("ProjectReference").ShouldBeEmpty();
    }
}
