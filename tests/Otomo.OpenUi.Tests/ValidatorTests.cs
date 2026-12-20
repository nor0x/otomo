using System.Text;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.OpenUi.Tests;

/// <summary>otomo's rules on top of OpenUI's checks (spec 27 §4.4, §5.3, §5.6, §8).</summary>
public sealed class ValidatorTests
{
    private readonly OpenUiValidator _validator = new();

    private IReadOnlyList<string> Codes(string program, OpenUiContext context = OpenUiContext.Message) =>
        [.. _validator.Validate(program, context).Errors.Where(e => e.IsError).Select(e => e.Code)];

    [Fact]
    public void The_gallery_program_of_the_accessibility_check_is_valid()
    {
        // web/tests/e2e/scripts/openui-gallery.json: every component of the library (OU-10); the web test checks coverage.
        using var script = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "web", "tests", "e2e", "scripts", "openui-gallery.json")));
        var text = string.Concat(script.RootElement.GetProperty("turns")[0].GetProperty("text").EnumerateArray().Select(t => t.GetString()));
        var block = OpenUiFences.Extract(text).ShouldHaveSingleItem();
        _validator.Validate(block.Program, OpenUiContext.Message).Errors.ShouldBeEmpty();
    }

    public static TheoryData<int, string> PromptExamples()
    {
        var data = new TheoryData<int, string>();
        var prompt = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "Otomo.Runtime", "Prompts", "openui.md"));
        foreach (var block in OpenUiFences.Extract(prompt))
        {
            data.Add(block.Index, block.Program);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(PromptExamples))]
    public void Examples_in_the_prompt_are_valid(int index, string program)
    {
        _ = index;
        _validator.Validate(program, OpenUiContext.Message).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void The_prompt_has_its_examples() => PromptExamples().Count.ShouldBe(4);

    [Fact]
    public void Library_errors_come_from_the_parser()
    {
        Codes("root = Stack([Chartt(\"x\")])").ShouldBe(["unknown-component"]);
        Codes("root = Heading()").ShouldContain("missing-required");
    }

    [Fact]
    public void An_empty_program_failed_to_parse()
    {
        Codes("").ShouldBe(["parse-failed"]);
        Codes("just some prose").ShouldBe(["parse-failed"]);
    }

    [Fact]
    public void A_program_without_a_component_has_no_root() => Codes("root = 1").ShouldBe(["no-root"]);

    [Fact]
    public void Programs_over_64_KB_are_too_large()
    {
        var text = new string('x', OpenUiLimits.ProgramBytes - 40);
        var atLimit = $"root = Text(\"{text}\")";
        Encoding.UTF8.GetByteCount(atLimit).ShouldBeLessThanOrEqualTo(OpenUiLimits.ProgramBytes);
        Codes(atLimit).ShouldBeEmpty();

        // UTF-8 bytes count, not characters.
        Codes($"root = Text(\"{new string('é', OpenUiLimits.ProgramBytes / 2)}\")").ShouldBe(["too-large"]);
    }

    [Fact]
    public void Programs_over_2000_statements_are_too_large()
    {
        string Program(int texts) =>
            "root = Stack([" + string.Join(", ", Enumerable.Range(0, texts).Select(i => $"t{i}")) + "])\n"
            + string.Join('\n', Enumerable.Range(0, texts).Select(i => $"t{i} = Text(\"{i}\")"));

        Codes(Program(OpenUiLimits.Statements - 1)).ShouldBeEmpty();
        Codes(Program(OpenUiLimits.Statements)).ShouldBe(["too-large"]);
    }

    [Fact]
    public void Components_over_the_node_limit_are_too_large()
    {
        var items = string.Join(", ", Enumerable.Range(0, OpenUiLimits.RenderedNodes).Select(_ => "Text(\"a\")"));
        Codes($"root = Stack([{items}])").ShouldBe(["too-large"]);
    }

    [Fact]
    public void Nesting_over_32_levels_is_too_deep()
    {
        static string Nested(int depth) => "root = " + string.Concat(Enumerable.Repeat("Stack([", depth - 1)) + "Text(\"a\")" + string.Concat(Enumerable.Repeat("])", depth - 1));

        Codes(Nested(OpenUiLimits.Depth)).ShouldBeEmpty();
        Codes(Nested(OpenUiLimits.Depth + 1)).ShouldBe(["too-deep"]);
        // Far deeper than the parser follows: still an answer, not a crash.
        Codes(Nested(5_000)).ShouldContain("too-deep");
    }

    [Fact]
    public void Mutations_are_unavailable() =>
        Codes("root = Stack([b])\nsave = Mutation(\"home.agents\", {})\nb = Button(\"Save\", @Run(save))").ShouldContain("mutation-unavailable");

    [Fact]
    public void Query_tools_must_exist_and_be_allowed_in_the_context()
    {
        const string Home = "root = Stack([s])\nq = Query(\"home.agents\", {}, {agents: []})\ns = Stat(\"Agents\", @Count(q.agents))";
        Codes(Home).ShouldBeEmpty();
        Codes(Home, OpenUiContext.Question).ShouldBeEmpty();

        Codes(Home.Replace("home.agents", "home.secrets", StringComparison.Ordinal)).ShouldBe(["query-unavailable"]);
        Codes("root = Stack([s])\nq = Query(tool, {}, {})\ntool = \"home.agents\"\ns = Stat(\"n\", @Count(q.rows))").ShouldContain("query-unavailable");

        const string File = "root = Stack([s])\nq = Query(\"file\", {path: \"sales.csv\"}, {rows: []})\ns = Stat(\"Rows\", @Count(q.rows))";
        Codes(File, OpenUiContext.Artifact).ShouldBeEmpty();
        Codes(File, OpenUiContext.Message).ShouldBe(["query-unavailable"]);
        Codes(File, OpenUiContext.Question).ShouldBe(["query-unavailable"]);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("file")]
    [InlineData("Password")]
    public void Password_and_file_inputs_are_forbidden(string type)
    {
        var errors = _validator.Validate($"root = Form(\"f\", b, [i])\nb = Button(\"Save\")\ni = Input(\"secret\", \"Key\", \"{type}\")", OpenUiContext.Message).Errors;
        errors.Select(e => e.Code).ShouldBe(["forbidden-input-type"]);
        errors[0].StatementId.ShouldBe("i");
    }

    [Fact]
    public void Ordinary_input_types_pass() =>
        Codes("root = Form(\"f\", b, [i])\nb = Button(\"Save\")\ni = Input(\"mail\", \"Mail\", \"email\")").ShouldBeEmpty();

    [Fact]
    public void Warnings_do_not_make_a_program_invalid()
    {
        var validation = _validator.Validate("page = Stack([Text(\"a\")])", OpenUiContext.Message);
        validation.Errors.Select(e => (e.Code, e.Severity)).ShouldBe([("no-root", OpenUiSeverity.Warning)]);
        validation.IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Limits_match_the_renderer()
    {
        var source = File.ReadAllText(Path.Combine(RepoPaths.Root, "web", "src", "lib", "openui", "limits.ts"));
        var expected = new Dictionary<string, int>
        {
            ["programBytes"] = OpenUiLimits.ProgramBytes,
            ["blocksPerMessage"] = OpenUiLimits.BlocksPerMessage,
            ["statements"] = OpenUiLimits.Statements,
            ["renderedNodes"] = OpenUiLimits.RenderedNodes,
            ["depth"] = OpenUiLimits.Depth,
            ["tableRows"] = OpenUiLimits.TableRows,
            ["minRefreshSeconds"] = OpenUiLimits.MinRefreshSeconds,
            ["actionPayloadBytes"] = OpenUiLimits.ActionPayloadBytes,
            ["actionLabelChars"] = OpenUiLimits.ActionLabelChars,
            ["actionMessageChars"] = OpenUiLimits.ActionMessageChars,
        };
        var found = System.Text.RegularExpressions.Regex.Matches(source, @"^\s*(\w+):\s*([\d\s*]+),?\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Split('*').Select(x => int.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture)).Aggregate(1, (a, b) => a * b));
        found.ShouldBe(expected, ignoreOrder: true);
    }
}
