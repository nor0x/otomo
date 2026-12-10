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
        ["Otomo.Runtime"] = ["Otomo.Core", "Otomo.Durable", "Otomo.Providers", "Otomo.Sandbox", "Otomo.Knowledge", "Otomo.Mcp"],
        ["Otomo.ExternalHarness"] = ["Otomo.Runtime"],
        ["Otomo.Server"] = ["Otomo.Persistence", "Otomo.Persistence.Sqlite", "Otomo.Persistence.Postgres", "Otomo.Runtime", "Otomo.ExternalHarness"],
        ["Otomo.Server.Host"] = ["Otomo.Server"],
        ["Otomo.Sandboxd"] = [],
    };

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
    public void Durable_does_not_know_the_otomo_domain()
    {
        var path = Path.Combine(RepoPaths.Root, "src", "Otomo.Durable", "Otomo.Durable.csproj");
        XDocument.Load(path).Descendants("ProjectReference").ShouldBeEmpty();
    }
}
