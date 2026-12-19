using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.OpenUi.Tests;

/// <summary>
/// Writes <c>tests/fixtures/openui/crosscheck.json</c> (spec 27 §10): every fixture program and every example of the
/// prompt with what the C# parser makes of it. <c>web/src/lib/openui/crosscheck.spec.ts</c> parses the same programs
/// with lang-core and fails on any difference. Set <c>OTOMO_UPDATE_GOLDEN=1</c> to rewrite the file.
/// </summary>
public sealed class CrossCheckTests
{
    private static readonly string s_path = Path.Combine(RepoPaths.Root, "tests", "fixtures", "openui", "crosscheck.json");

    private static JsonObject Entry(string id, string library, string program, OpenUiLibrarySpec spec)
    {
        var result = OpenUiParser.Parse(program, spec);
        return new JsonObject
        {
            ["id"] = id,
            ["library"] = library,
            ["program"] = program,
            ["root"] = result.Root,
            ["errors"] = new JsonArray([.. result.Errors.Select(e => new JsonObject { ["code"] = e.Code, ["statementId"] = e.StatementId, ["severity"] = e.Severity })]),
            ["unresolved"] = new JsonArray([.. result.Unresolved.Distinct().Order(StringComparer.Ordinal).Select(x => JsonValue.Create(x))]),
            ["orphans"] = new JsonArray([.. result.Orphans.Order(StringComparer.Ordinal).Select(x => JsonValue.Create(x))]),
            ["incomplete"] = result.Incomplete,
            ["statements"] = result.Statements.Count,
        };
    }

    internal static string Build()
    {
        var entries = new JsonArray();
        foreach (var (id, program) in Fixtures.AllPrograms())
        {
            entries.Add(Entry(id, "fixture", program, Fixtures.Library));
        }
        var prompt = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "Otomo.Runtime", "Prompts", "openui.md"));
        foreach (var block in OpenUiFences.Extract(prompt))
        {
            entries.Add(Entry($"prompt/{block.Index}", "otomo", block.Program, OpenUiLibrarySpec.Otomo));
        }
        var root = new JsonObject
        {
            ["note"] = "Written by Otomo.OpenUi.Tests (CrossCheckTests); read by web/src/lib/openui/crosscheck.spec.ts. Do not edit.",
            ["programs"] = entries,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
    }

    [Fact]
    public void Cross_check_file_is_current()
    {
        var content = Build();
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(s_path, content);
        }
        File.Exists(s_path).ShouldBeTrue($"{s_path} is missing; run with OTOMO_UPDATE_GOLDEN=1 to create it.");
        File.ReadAllText(s_path).ReplaceLineEndings("\n").ShouldBe(content, "crosscheck.json is out of date; run the .NET tests with OTOMO_UPDATE_GOLDEN=1 and commit it.");
    }
}
