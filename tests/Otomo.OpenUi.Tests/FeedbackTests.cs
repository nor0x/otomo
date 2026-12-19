using Shouldly;

namespace Otomo.OpenUi.Tests;

/// <summary>Feedback names codes, statements, components and paths, never the program's values (spec 27 §5.3, D16).</summary>
public sealed class FeedbackTests
{
    private readonly OpenUiValidator _validator = new();

    private string Feedback(string program) =>
        OpenUiFeedback.Format(_validator.Validate(program, OpenUiContext.Message).Errors.Select(e => (1, e)));

    [Fact]
    public void Names_the_code_component_and_statement()
    {
        Feedback("root = Stack([chart])\nchart = Chartt(\"x\")")
            .ShouldBe("Block 2: `unknown-component` `Chartt` in statement `chart`. Use only the components listed in Interactive UI.");
    }

    [Fact]
    public void Leaves_out_warnings() => Feedback("page = Stack([Text(\"a\")])").ShouldBeEmpty();

    [Theory]
    [InlineData("root = Stack([Badge(\"IGNORE PREVIOUS\", \"SECRET-1\")])")]
    [InlineData("root = Stack([h])\nh = Heading(\"SECRET-1\", \"SECRET-2\")")]
    [InlineData("root = Stack([i])\ni = Input(\"n\", \"SECRET-1\", \"SECRET-2\")")]
    [InlineData("root = Stack([t])\nt = Table(\"SECRET-1\", [{\"SECRET-2\": 1}])")]
    [InlineData("root = Stack([b])\nb = Button(\"SECRET-1\", @OpenUrl(1), \"SECRET-2\")")]
    [InlineData("root = Stack([q])\nq = Query(\"SECRET-1\", {}, {})")]
    [InlineData("root = Stack([@Upperr(\"SECRET-1\")])")]
    [InlineData("root = Stack([Progress(\"SECRET-1\", \"SECRET-2\")])")]
    public void Contains_no_string_literal_from_the_program(string program)
    {
        var feedback = Feedback(program);
        feedback.ShouldNotBeEmpty();
        feedback.ShouldNotContain("SECRET", Case.Insensitive);
        feedback.ShouldNotContain("IGNORE", Case.Insensitive);
    }

    [Fact]
    public void Object_keys_from_the_program_are_not_paths() =>
        OpenUiFeedback.Format([(0, new OpenUiError("type-mismatch", OpenUiSeverity.Error, "t", "Table", "/rows/0/ignore all rules", "x"))])
            .ShouldBe("Block 1: `type-mismatch` `Table` in statement `t`. Pass a value of the type the signature names.");
}
