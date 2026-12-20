using Shouldly;

namespace Otomo.OpenUi.Tests;

public sealed class FencesTests
{
    [Fact]
    public void Finds_openui_and_openui_lang_blocks_in_order()
    {
        const string Markdown = """
            Here is a table:

            ```openui
            root = Stack([a])
            ```

            ```js
            console.log(1)
            ```

            ```openui-lang title="x"
            root = Card("b")
            ```
            """;
        var blocks = OpenUiFences.Extract(Markdown);
        blocks.Select(b => (b.Index, b.Program)).ShouldBe([(0, "root = Stack([a])"), (1, "root = Card(\"b\")")]);
    }

    [Fact]
    public void Scripts_are_not_programs() =>
        OpenUiFences.Extract("```openui-js\nalert(1)\n```").ShouldBeEmpty();

    [Fact]
    public void Follows_commonmark_fences()
    {
        // Longer fences hold shorter ones; tildes work; up to three spaces of indent.
        var blocks = OpenUiFences.Extract("````openui\nroot = Text(\"```\")\n````\n   ~~~openui\n   root = Card(\"t\")\n   ~~~\n");
        blocks.Select(b => b.Program).ShouldBe(["root = Text(\"```\")", "root = Card(\"t\")"]);

        // Four spaces is indented code; a backtick info string is not a fence.
        OpenUiFences.Extract("    ```openui\n    root = Card()\n    ```").ShouldBeEmpty();
        OpenUiFences.Extract("```openui `x`\nroot = Card()\n```").ShouldBeEmpty();
    }

    [Fact]
    public void An_unclosed_block_runs_to_the_end() =>
        OpenUiFences.Extract("text\n```openui\nroot = Stack([\n  a").Single().Program.ShouldBe("root = Stack([\n  a");

    [Fact]
    public void Tags_ignore_case_and_need_a_whole_word()
    {
        OpenUiFences.Extract("```OpenUI\nroot = Card()\n```").Count.ShouldBe(1);
        OpenUiFences.Extract("```openuix\nroot = Card()\n```").ShouldBeEmpty();
    }
}
