using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Knowledge.Extraction;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Knowledge.Tests;

/// <summary>KN-02: document extraction with xberg, its limits and the golden markdown of the fixture documents.</summary>
public sealed class ExtractionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(string name) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "knowledge", name);

    internal static XbergDocumentExtractor Extractor(KnowledgeOptions? options = null) =>
        new(Options.Create(options ?? new KnowledgeOptions { Ocr = "off" }), NullLogger<XbergDocumentExtractor>.Instance);

    private static void SkipWithoutXberg() =>
        Assert.SkipUnless(XbergPlatform.IsAvailable, $"xberg does not load on {RuntimeInformation.RuntimeIdentifier}.");

    [Theory]
    [InlineData("otters.pdf", "application/pdf", "Otter Field Guide", 2)]
    [InlineData("lighthouse.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", null, 1)]
    [InlineData("tidepools.html", "text/html", "Tide Pool Notes", null)]
    [InlineData("glaciers.md", "text/markdown", "Glacier Primer", null)]
    public async Task Fixture_documents_extract_to_the_expected_markdown(string file, string mimeType, string? title, int? pages)
    {
        if (!XbergDocumentExtractor.IsPlainText(mimeType))
        {
            SkipWithoutXberg();
        }
        var bytes = await File.ReadAllBytesAsync(FixturePath(file), Ct);

        var result = await Extractor().ExtractAsync(bytes, new ExtractionRequest(mimeType, file, PageMarkers: true), Ct);

        result.Title.ShouldBe(title);
        result.PageCount.ShouldBe(pages);
        result.OcrUsed.ShouldBeFalse();
        var golden = FixturePath(Path.Combine("expected", Path.GetFileNameWithoutExtension(file) + ".md"));
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(golden)!);
            await File.WriteAllTextAsync(golden, result.Text, Ct);
        }
        File.Exists(golden).ShouldBeTrue($"Golden file {golden} is missing; run with OTOMO_UPDATE_GOLDEN=1 to create it.");
        result.Text.ShouldBe((await File.ReadAllTextAsync(golden, Ct)).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Page_markers_are_kept_only_on_request_and_text_output_has_no_markdown()
    {
        SkipWithoutXberg();
        var pdf = await File.ReadAllBytesAsync(FixturePath("otters.pdf"), Ct);
        var extractor = Extractor();

        var withMarkers = await extractor.ExtractAsync(pdf, new ExtractionRequest("application/pdf", "otters.pdf", PageMarkers: true), Ct);
        var without = await extractor.ExtractAsync(pdf, new ExtractionRequest("application/pdf", "otters.pdf"), Ct);
        var html = await File.ReadAllBytesAsync(FixturePath("tidepools.html"), Ct);
        var text = await extractor.ExtractAsync(html, new ExtractionRequest("text/html", null, ExtractOutput.Text), Ct);

        XbergDocumentExtractor.PageMarker().Matches(withMarkers.Text).Select(m => m.Groups[1].Value).ShouldBe(["1", "2"]);
        without.Text.ShouldNotContain("<!-- PAGE");
        without.Text.ShouldContain("# Habitat");
        text.Text.ShouldContain("Tide Pools");
        text.Text.ShouldNotContain("# ");
        text.Text.ShouldNotContain("never extracted");
    }

    [Fact]
    public async Task Documents_over_the_size_limit_are_refused_before_extraction()
    {
        var called = false;
        var extractor = new XbergDocumentExtractor(Options.Create(new KnowledgeOptions { MaxDocumentMb = 1 }), NullLogger<XbergDocumentExtractor>.Instance)
        {
            Native = (_, _) =>
            {
                called = true;
                throw new InvalidOperationException("must not run");
            },
        };

        var error = await Should.ThrowAsync<OtomoException>(() =>
            extractor.ExtractAsync(new byte[1024 * 1024 + 1], new ExtractionRequest("application/pdf", "big.pdf"), Ct));
        var markdown = await Should.ThrowAsync<OtomoException>(() =>
            extractor.ExtractAsync(new byte[1024 * 1024 + 1], new ExtractionRequest("text/markdown", "big.md"), Ct));

        error.ErrorCode.ShouldBe("document_too_large");
        markdown.ErrorCode.ShouldBe("document_too_large");
        called.ShouldBeFalse();
    }

    [Fact]
    public async Task Extraction_that_runs_past_the_timeout_fails_and_the_config_carries_the_limits()
    {
        SkipWithoutXberg();
        Xberg.ExtractionConfig? seen = null;
        var never = new TaskCompletionSource<Xberg.ExtractionResult>();
        var extractor = new XbergDocumentExtractor(Options.Create(new KnowledgeOptions { Ocr = "off" }), NullLogger<XbergDocumentExtractor>.Instance)
        {
            Native = (_, config) =>
            {
                seen = config;
                return never.Task;
            },
            Timeout = TimeSpan.FromMilliseconds(200),
            TimeoutGrace = TimeSpan.Zero,
        };

        var error = await Should.ThrowAsync<OtomoException>(() =>
            extractor.ExtractAsync("%PDF-1.4"u8.ToArray(), new ExtractionRequest("application/pdf", "slow.pdf"), Ct));

        error.ErrorCode.ShouldBe("extraction_timeout");
        seen.ShouldNotBeNull();
        seen.ExtractionTimeoutSecs.ShouldBe(1UL);
        seen.UseCache.ShouldBe(false);
        seen.DisableOcr.ShouldBe(true);
        seen.UseLayoutForMarkdown.ShouldBe(false);
        seen.MaxArchiveDepth.ShouldBe(2UL);
        seen.SecurityLimits!.MaxCompressionRatio.ShouldBe(100UL);
        seen.SecurityLimits.MaxArchiveSize.ShouldBe((ulong)new KnowledgeOptions().MaxDocumentBytes);
    }

    [Fact]
    public void The_default_timeout_is_five_minutes()
    {
        new KnowledgeOptions().ExtractionTimeoutMinutes.ShouldBe(5);
    }

    [Fact]
    public async Task Archive_bombs_are_refused()
    {
        SkipWithoutXberg();
        // 64 MB of zeros compress to about 64 KB: a ratio near 1000:1, far over the limit of 100.
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("zeros.txt", CompressionLevel.SmallestSize);
            await using var stream = await entry.OpenAsync(Ct);
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 64; i++)
            {
                await stream.WriteAsync(block, Ct);
            }
        }

        var started = TimeProvider.System.GetTimestamp();
        var error = await Should.ThrowAsync<OtomoException>(() =>
            Extractor().ExtractAsync(zip.ToArray(), new ExtractionRequest("application/zip", "bomb.zip"), Ct));

        error.ErrorCode.ShouldBe("extraction_failed");
        error.Message.ShouldContain("bomb", Case.Insensitive);
        TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Corrupt_documents_fail_with_a_short_error()
    {
        SkipWithoutXberg();

        var error = await Should.ThrowAsync<OtomoException>(() =>
            Extractor().ExtractAsync("%PDF-1.7 this is not really a pdf"u8.ToArray(), new ExtractionRequest("application/pdf", "broken.pdf"), Ct));

        error.ErrorCode.ShouldBe("extraction_failed");
        error.StatusCode.ShouldBe(422);
        error.Message.Length.ShouldBeLessThanOrEqualTo(500);
    }

    [Fact]
    public async Task Markdown_and_text_bypass_xberg()
    {
        var extractor = new XbergDocumentExtractor(Options.Create(new KnowledgeOptions()), NullLogger<XbergDocumentExtractor>.Instance)
        {
            Native = (_, _) => throw new InvalidOperationException("must not run"),
        };
        byte[] bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Line one\r\n\r\n\r\n\r\nLine two")];

        var result = await extractor.ExtractAsync(bom, new ExtractionRequest("text/plain; charset=utf-8", "notes.txt"), Ct);

        result.Text.ShouldBe("Line one\n\nLine two\n");
        result.Title.ShouldBeNull();
        XbergDocumentExtractor.IsPlainText("text/x-markdown").ShouldBeTrue();
        XbergDocumentExtractor.IsPlainText("text/html").ShouldBeFalse();
    }

    [Theory]
    [InlineData("linux-x64", true)]
    [InlineData("linux-arm64", true)]
    [InlineData("osx-arm64", true)]
    [InlineData("win-x64", true)]
    [InlineData("linux-musl-x64", false)]
    [InlineData("freebsd-x64", false)]
    [InlineData("android-arm64", false)]
    [InlineData("ios-arm64", false)]
    public void Only_runtimes_xberg_ships_for_are_supported(string runtime, bool supported) =>
        XbergPlatform.IsSupportedRuntime(runtime).ShouldBe(supported);

    [Fact]
    public void Xberg_loads_on_supported_development_platforms()
    {
        Assert.SkipUnless(XbergPlatform.IsSupportedRuntime(RuntimeInformation.RuntimeIdentifier), "Not a supported runtime.");
        XbergPlatform.IsAvailable.ShouldBeTrue();
        Extractor().IsAvailable.ShouldBeTrue();
    }
}
