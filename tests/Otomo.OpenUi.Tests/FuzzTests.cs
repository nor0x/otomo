using Shouldly;

namespace Otomo.OpenUi.Tests;

/// <summary>The parser never throws: OpenUI Lang has no syntax errors (§1.1), and the validator answers everything.</summary>
public sealed class FuzzTests
{
    private static readonly OpenUiValidator s_validator = new();

    private static void Check(string program)
    {
        var result = OpenUiParser.Parse(program, Fixtures.Library);
        Fixtures.Evaluate(result);
        s_validator.Validate(program, OpenUiContext.Artifact);
    }

    [Fact]
    public void Every_truncation_of_every_fixture_parses()
    {
        var count = 0;
        foreach (var (id, program) in Fixtures.AllPrograms())
        {
            for (var length = 0; length <= program.Length; length++)
            {
                Should.NotThrow(() => Check(program[..length]), $"{id} truncated to {length}");
                count++;
            }
        }
        count.ShouldBeGreaterThan(1000);
    }

    [Fact]
    public void Random_edits_of_the_fixtures_parse()
    {
        string[] pieces = ["(", ")", "[", "]", "{", "}", "\"", "'", "\\", "\n", ",", ":", "?", "=", "==", "$x", "@Each", "@", "-", "1e", ".", "Stack(", "root =", "Query(", "```", "//", "#", "\u2028", "\0", "😀"];
        var random = new Random(27);
        var programs = Fixtures.AllPrograms().Select(p => p.Program).ToList();
        for (var i = 0; i < 5000; i++)
        {
            var text = programs[random.Next(programs.Count)];
            for (var edit = random.Next(1, 6); edit > 0; edit--)
            {
                var at = random.Next(text.Length + 1);
                text = random.Next(3) switch
                {
                    0 => text[..at] + pieces[random.Next(pieces.Length)] + text[at..],
                    1 when text.Length > 0 => text.Remove(Math.Min(at, text.Length - 1), Math.Min(random.Next(1, 8), text.Length - Math.Min(at, text.Length - 1))),
                    _ => text[..at] + text[random.Next(text.Length + 1)..],
                };
            }
            var copy = text;
            Should.NotThrow(() => Check(copy), copy);
        }
    }

    [Theory]
    [InlineData(10_000, "[")]
    [InlineData(10_000, "Stack([")]
    [InlineData(10_000, "-")]
    [InlineData(10_000, "!")]
    [InlineData(10_000, "(")]
    [InlineData(10_000, "{a: ")]
    [InlineData(10_000, "1 ? ")]
    [InlineData(10_000, "a.")]
    public void Deep_nesting_does_not_overflow(int depth, string piece)
    {
        var program = "root = " + string.Concat(Enumerable.Repeat(piece, depth)) + "1";
        Should.NotThrow(() => Check(program));
    }

    [Fact]
    public void A_tree_that_contains_itself_does_not_overflow() =>
        Should.NotThrow(() => Check("$v = root\nroot = Stack([Text($v)])"));

    [Fact]
    public void Long_reference_chains_do_not_overflow()
    {
        var program = "root = Stack([s0])\n" + string.Join('\n', Enumerable.Range(0, 1499).Select(i => $"s{i} = Stack([s{i + 1}])")) + "\ns1499 = Text(\"end\")";
        Should.NotThrow(() => Check(program));
        s_validator.Validate(program, OpenUiContext.Message).Errors.Select(e => e.Code).ShouldContain("too-deep");
    }
}
