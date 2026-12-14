using Otomo.Core;
using Otomo.Knowledge.Chunking;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Knowledge.Tests;

/// <summary>KN-03: the deterministic markdown chunker.</summary>
public sealed class ChunkerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(params string[] path) => Path.Combine([RepoPaths.Root, "tests", "fixtures", "knowledge", .. path]);

    private static async Task<string> HandbookAsync() => await File.ReadAllTextAsync(Fixture("chunking", "handbook.md"), Ct);

    [Theory]
    [InlineData(200, 30)]
    [InlineData(800, 100)]
    public async Task Handbook_chunks_match_the_golden_file(int target, int overlap)
    {
        var chunks = MarkdownChunker.Chunk(await HandbookAsync(), new ChunkingSettings(target, overlap));
        var actual = MarkdownChunker.Describe(chunks);

        var golden = Fixture("chunking", $"handbook-{target}.txt");
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_GOLDEN") == "1")
        {
            await File.WriteAllTextAsync(golden, actual, Ct);
        }
        File.Exists(golden).ShouldBeTrue($"Golden file {golden} is missing; run with OTOMO_UPDATE_GOLDEN=1 to create it.");
        actual.ShouldBe((await File.ReadAllTextAsync(golden, Ct)).ReplaceLineEndings("\n"));
    }

    /// <summary>Whole code blocks and tables may make a chunk larger than the target (spec 11 KN-03).</summary>
    private static bool HasWholeBlock(TextChunk chunk) =>
        chunk.Text.Contains("```", StringComparison.Ordinal) || chunk.Text.Split('\n').Any(l => l.StartsWith('|'));

    [Theory]
    [InlineData(120, 20)]
    [InlineData(200, 30)]
    [InlineData(300, 0)]
    [InlineData(500, 60)]
    [InlineData(800, 100)]
    public async Task Chunk_sizes_stay_within_15_percent_of_the_target(int target, int overlap)
    {
        var plain = string.Join("\n\n", Enumerable.Range(0, 60).Select(i =>
            $"Paragraph {i} explains how the keeper logs weather readings. It also covers the fog signal and the lamp. " +
            $"Readings are taken every {i % 7 + 1} hours, and anomalies are reported to the harbor office at once."));
        foreach (var markdown in new[] { await HandbookAsync(), plain })
        {
            var chunks = MarkdownChunker.Chunk(markdown, new ChunkingSettings(target, overlap));
            chunks.Count.ShouldBeGreaterThan(1);
            for (var i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                var lastOfSection = i == chunks.Count - 1 || !chunks[i + 1].Headings.SequenceEqual(chunk.Headings);
                if (HasWholeBlock(chunk) || (lastOfSection && chunk.TokenCount < target))
                {
                    chunk.TokenCount.ShouldBeLessThanOrEqualTo(2 * target + 10, $"chunk {i}");
                    continue;
                }
                chunk.TokenCount.ShouldBeInRange((int)(target * 0.85), (int)(target * 1.15), $"chunk {i} of target {target}:\n{chunk.Text}");
            }
        }
    }

    [Fact]
    public async Task Chunking_is_deterministic_and_chunks_point_back_into_the_source()
    {
        var markdown = await HandbookAsync();
        var settings = new ChunkingSettings(250, 40);

        var first = MarkdownChunker.Chunk(markdown, settings);
        var second = MarkdownChunker.Chunk(markdown, settings);

        MarkdownChunker.Describe(second).ShouldBe(MarkdownChunker.Describe(first));
        first.Select(c => c.Index).ShouldBe(Enumerable.Range(0, first.Count));
        foreach (var chunk in first)
        {
            chunk.Text.ShouldNotContain("<!-- PAGE");
            var source = markdown[chunk.CharStart..chunk.CharEnd];
            source.ShouldStartWith(chunk.Text[..20]);
            source.ShouldEndWith(chunk.Text[^20..]);
            chunk.TokenCount.ShouldBe(TokenCounter.Count(chunk.Text));
        }
    }

    [Fact]
    public async Task Headings_split_sections_and_are_kept_as_a_path()
    {
        var chunks = MarkdownChunker.Chunk(await HandbookAsync(), new ChunkingSettings());

        chunks[0].Headings.ShouldBe(["Lighthouse Operations Handbook"]);
        chunks[0].Text.ShouldStartWith("# Lighthouse Operations Handbook\n\n");
        chunks.ShouldContain(c => c.Headings.SequenceEqual(new[] { "Lighthouse Operations Handbook", "Daily duties", "Checklist" }));
        // A heading with nothing under it but a subheading goes into the subheading's chunk.
        var last = chunks[^1];
        last.Headings.ShouldBe(["Lighthouse Operations Handbook", "Appendix", "Empty section", "Contact"]);
        last.Text.ShouldBe("### Empty section\n\n#### Contact\n\nWrite to the harbor office.");
        // No chunk mixes two sections.
        chunks.Count(c => c.Text.Contains("## Equipment", StringComparison.Ordinal)).ShouldBe(1);
        chunks.Single(c => c.Text.Contains("## Equipment", StringComparison.Ordinal)).Text.ShouldStartWith("## Equipment");
    }

    [Fact]
    public async Task Without_heading_splits_chunks_run_across_sections()
    {
        var chunks = MarkdownChunker.Chunk(await HandbookAsync(), new ChunkingSettings(800, 100, SplitOnHeadings: false));

        chunks.ShouldContain(c => c.Text.Contains("\n## ", StringComparison.Ordinal));
        chunks.Count.ShouldBeLessThan(MarkdownChunker.Chunk(await HandbookAsync(), new ChunkingSettings()).Count);
    }

    [Fact]
    public void Chunks_of_a_section_overlap_by_whole_sentences()
    {
        var sentences = Enumerable.Range(0, 80).Select(i => $"Sentence number {i} talks about the tide and the harbor lights.").ToArray();
        var chunks = MarkdownChunker.Chunk(string.Join(" ", sentences), new ChunkingSettings(100, 30));

        chunks.Count.ShouldBeGreaterThan(3);
        for (var i = 1; i < chunks.Count; i++)
        {
            var previousLast = chunks[i - 1].Text.Split(". ")[^1].TrimEnd('.');
            chunks[i].Text.ShouldStartWith(previousLast.Split(' ')[0] + " ");
            chunks[i].Text.ShouldContain(previousLast);
            chunks[i].CharStart.ShouldBeLessThan(chunks[i - 1].CharEnd);
        }
    }

    [Fact]
    public void Code_blocks_and_tables_stay_whole_up_to_twice_the_target()
    {
        var code = "```csharp\n" + string.Join("\n", Enumerable.Range(0, 20).Select(i => $"var value{i} = Compute({i}); // step {i}")) + "\n```";
        var table = "| A | B |\n| --- | --- |\n" + string.Join("\n", Enumerable.Range(0, 15).Select(i => $"| row {i} | value {i * 3} |"));
        var intro = string.Join(" ", Enumerable.Range(0, 12).Select(i => $"Intro sentence {i} describes the setup."));
        var markdown = $"{intro}\n\n{code}\n\n{table}\n\nThe end.";
        var codeTokens = TokenCounter.Count(code);

        var chunks = MarkdownChunker.Chunk(markdown, new ChunkingSettings(codeTokens * 2 / 3, 10));

        chunks.Count(c => c.Text.Contains(code, StringComparison.Ordinal)).ShouldBe(1);
        chunks.Count(c => c.Text.Contains(table, StringComparison.Ordinal)).ShouldBe(1);

        // Over twice the target, a code block is split by lines and never cut inside a line.
        var split = MarkdownChunker.Chunk(code, new ChunkingSettings(codeTokens / 4, 0));
        split.Count.ShouldBeGreaterThan(2);
        split.SelectMany(c => c.Text.Split('\n')).ShouldBe(code.Split('\n'));
    }

    [Fact]
    public async Task Page_markers_set_the_page_of_each_chunk()
    {
        var markdown = await File.ReadAllTextAsync(Fixture("expected", "otters.md"), Ct);

        var chunks = MarkdownChunker.Chunk(markdown, new ChunkingSettings());

        chunks.Select(c => (c.Page, c.Headings[0])).ShouldBe([(1, "Otter Field Guide"), (2, "Habitat")]);
        chunks[1].Text.ShouldBe("# Habitat\n\nRiver otters prefer clean freshwater streams and lakes. Kelp forests shelter sea otter families from storms.");
        MarkdownChunker.Chunk("No markers here.", new ChunkingSettings()).Single().Page.ShouldBeNull();
    }

    [Fact]
    public void Long_sentences_are_split_at_word_boundaries()
    {
        var words = string.Join(" ", Enumerable.Range(0, 600).Select(i => $"word{i}"));

        var chunks = MarkdownChunker.Chunk(words, new ChunkingSettings(100, 0));

        chunks.Count.ShouldBeGreaterThan(5);
        string.Join(" ", chunks.Select(c => c.Text)).ShouldBe(words);
        chunks.SkipLast(1).ShouldAllBe(c => c.TokenCount >= 85 && c.TokenCount <= 115);
    }

    [Fact]
    public void Empty_input_gives_no_chunks()
    {
        MarkdownChunker.Chunk("", new ChunkingSettings()).ShouldBeEmpty();
        MarkdownChunker.Chunk("\n\n<!-- PAGE 1 -->\n\n", new ChunkingSettings()).ShouldBeEmpty();
    }
}
