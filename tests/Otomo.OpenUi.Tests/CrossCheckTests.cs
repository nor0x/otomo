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

    /// <summary>Markdown whose openui blocks the SPA must number as the server does (spec 27 §5.1).</summary>
    private static readonly string[] FenceSamples =
    [
        "Text\n\n```openui\nroot = Stack([a])\n```\n\n```js\nx\n```\n\n```openui-lang title=\"t\"\nroot = Card(\"b\")\n```",
        "~~~OpenUI\nroot = Card(\"tilde\")\n~~~\n````openui\nroot = Text(\"```\")\n````",
        "   ```openui\n   root = Card(\"three spaces\")\n     indented more\n   ```\n    ```openui\n    root = Card(\"code\")\n    ```",
        "```openui `x`\nroot = Card()\n```\n```openuix\nroot = Card()\n```\n```openui-js\nalert(1)\n```",
        "- item\n\n  ```openui\n  root = Card(\"nested\")\n  ```\n\n> ```openui\n> root = Card(\"quoted\")\n> ```\n\n```openui\nroot = Card(\"top\")\n```",
        "```openui\r\nroot = Card(\"crlf\")\r\n```\r\nafter",
        "```openui\n```\n\n```openui\nroot = Text(\"a\n```\nb\")\n```",
        "Streaming:\n\n```openui\nroot = Stack([\n  Heading(\"open",
    ];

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
        var fences = new JsonArray();
        foreach (var markdown in FenceSamples.Append(prompt))
        {
            fences.Add(new JsonObject
            {
                ["markdown"] = markdown,
                ["blocks"] = new JsonArray([.. OpenUiFences.Extract(markdown).Select(b => new JsonObject { ["index"] = b.Index, ["program"] = b.Program })]),
            });
        }
        var root = new JsonObject
        {
            ["note"] = "Written by Otomo.OpenUi.Tests (CrossCheckTests); read by web/src/lib/openui/crosscheck.spec.ts. Do not edit.",
            ["programs"] = entries,
            ["fences"] = fences,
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
