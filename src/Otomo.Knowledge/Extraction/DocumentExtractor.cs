using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;

namespace Otomo.Knowledge.Extraction;

/// <summary>Markdown keeps headings, lists and tables; text is plain.</summary>
public enum ExtractOutput { Markdown, Text }

/// <summary>What to extract from a document.</summary>
/// <param name="MimeType">The document's media type (xberg also sniffs the content).</param>
/// <param name="FileName">Helps type detection; never opened as a path.</param>
/// <param name="Output">Markdown or plain text.</param>
/// <param name="PageMarkers">Keep <c>&lt;!-- PAGE n --&gt;</c> markers between pages of multi-page documents.</param>
/// <param name="Ocr">Run OCR on images and scanned pages when the OCR backend is available and allowed.</param>
public sealed record ExtractionRequest(string MimeType, string? FileName, ExtractOutput Output = ExtractOutput.Markdown, bool PageMarkers = false, bool Ocr = false);

/// <summary>The extracted text with the document's title and page count, when the document has them.</summary>
public sealed record ExtractedContent(string Text, string? Title, int? PageCount, string MimeType, bool OcrUsed);

/// <summary>
/// Turns documents (PDF, DOCX, HTML, ...) into markdown or text with xberg, in the server process (spec 11 §6.1 phase 1).
/// One shared service: knowledge ingestion and <c>web_fetch</c>'s HTML conversion both use it.
/// </summary>
public interface IDocumentExtractor
{
    /// <summary>xberg's native library loads on this platform (spec 11 KN-02).</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Extracts the content. Throws <see cref="OtomoException"/> <c>extraction_unavailable</c>, <c>document_too_large</c>,
    /// <c>extraction_timeout</c> or <c>extraction_failed</c>.
    /// </summary>
    Task<ExtractedContent> ExtractAsync(ReadOnlyMemory<byte> content, ExtractionRequest request, CancellationToken ct);
}

/// <summary>Where xberg's native library is shipped (its <c>runtime.*</c> packages) and whether it loads here.</summary>
public static class XbergPlatform
{
    /// <summary>The runtimes otomo supports for extraction (spec 11 KN-02); xberg also ships osx-x64 and win-arm64.</summary>
    public static IReadOnlyList<string> SupportedRuntimes { get; } = ["linux-x64", "linux-arm64", "osx-arm64", "osx-x64", "win-x64", "win-arm64"];

    private static readonly Lazy<bool> Loads = new(TryLoad);

    public static bool IsSupportedRuntime(string runtimeIdentifier) => SupportedRuntimes.Contains(runtimeIdentifier, StringComparer.OrdinalIgnoreCase);

    /// <summary>The current runtime is supported and the native library loads.</summary>
    public static bool IsAvailable => IsSupportedRuntime(RuntimeInformation.RuntimeIdentifier) && Loads.Value;

    private static bool TryLoad()
    {
        try
        {
            _ = Xberg.XbergConverter.ListOcrBackends();
            return true;
        }
        catch (Exception ex) when (IsNativeLoadFailure(ex))
        {
            return false;
        }
    }

    internal static bool IsNativeLoadFailure(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException;
}

/// <summary>
/// <see cref="IDocumentExtractor"/> on <c>XbergConverter</c> with the limits of spec 11 §8: the document size limit, a timeout
/// (5 minutes by default) enforced both by xberg and by the caller, archive-bomb limits, and no network: OCR only with the
/// local Tesseract backend, no layout models (which xberg would download on first use).
/// </summary>
public sealed partial class XbergDocumentExtractor(IOptions<KnowledgeOptions> options, ILogger<XbergDocumentExtractor> log) : IDocumentExtractor
{
    public const string OcrBackend = "tesseract";

    private readonly Lazy<bool> _ocrAvailable = new(() => DetectOcr(log));

    /// <summary>The native call; replaced in tests to simulate slow or failing extraction.</summary>
    internal Func<Xberg.ExtractInput, Xberg.ExtractionConfig, Task<Xberg.ExtractionResult>> Native { get; init; } = Xberg.XbergConverter.ExtractAsync;

    /// <summary>Replaced in tests with a short timeout.</summary>
    internal TimeSpan? Timeout { get; init; }

    /// <summary>How long past the timeout the caller waits before giving up on xberg's own timeout.</summary>
    internal TimeSpan TimeoutGrace { get; init; } = TimeSpan.FromSeconds(5);

    public bool IsAvailable => XbergPlatform.IsAvailable;

    /// <summary>OCR runs only when allowed by <c>Otomo:Knowledge:Ocr</c> and Tesseract is installed.</summary>
    public bool OcrEnabled => options.Value.Ocr.Trim().ToLowerInvariant() switch
    {
        "off" or "false" => false,
        _ => _ocrAvailable.Value,
    };

    public async Task<ExtractedContent> ExtractAsync(ReadOnlyMemory<byte> content, ExtractionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var o = options.Value;
        if (content.Length > o.MaxDocumentBytes)
        {
            throw new OtomoException("document_too_large", $"The document is larger than {o.MaxDocumentMb} MB.");
        }
        ct.ThrowIfCancellationRequested();
        if (IsPlainText(request.MimeType))
        {
            // Markdown and text are already what the chunker reads: decoded as they are, without xberg.
            var (plain, plainTitle) = StripFrontMatter(DecodeUtf8(content.Span));
            return new ExtractedContent(Normalize(plain), plainTitle, null, request.MimeType, false);
        }
        if (!IsAvailable)
        {
            throw OtomoException.Unavailable("extraction_unavailable", "Document extraction (xberg) is not available on this server's platform.");
        }

        var timeout = Timeout ?? TimeSpan.FromMinutes(Math.Max(1, o.ExtractionTimeoutMinutes));
        var ocr = request.Ocr && OcrEnabled;
        var config = Config(o, request, timeout, ocr);
        Xberg.ExtractionResult result;
        try
        {
            var input = Xberg.XbergConverter.ExtractInputFromBytes(content.ToArray(), request.MimeType, SafeFileName(request.FileName));
            // xberg's call takes no token: the timeout is enforced by xberg itself and, as a backstop, by waiting here.
            result = await Native(input, config).WaitAsync(timeout + TimeoutGrace, ct);
        }
        catch (TimeoutException)
        {
            throw new OtomoException("extraction_timeout", $"Extraction took longer than {timeout.TotalMinutes:0.#} minutes.");
        }
        catch (Exception ex) when (XbergPlatform.IsNativeLoadFailure(ex))
        {
            throw OtomoException.Unavailable("extraction_unavailable", "Document extraction (xberg) is not available on this server's platform.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not OtomoException)
        {
            log.LogInformation("Extraction of a {MimeType} document failed: {Error}", request.MimeType, ex.GetType().Name);
            throw new OtomoException("extraction_failed", Describe(ex), 422, ex);
        }

        if (result.Results is not { Count: > 0 } results)
        {
            var error = result.Errors?.FirstOrDefault()?.Message;
            throw new OtomoException("extraction_failed", error is null ? "The document has no extractable content." : Cut(error));
        }
        var document = results[0];
        var pages = document.Metadata?.Pages?.TotalCount is { } total ? (int?)Math.Min(total, int.MaxValue) : null;
        var (text, frontTitle) = StripFrontMatter(document.Content ?? "");
        if (!request.PageMarkers || pages is null or <= 1)
        {
            text = PageMarker().Replace(text, "\n\n");
        }
        text = Normalize(text);
        if (text.Length > o.MaxDocumentBytes)
        {
            throw new OtomoException("document_too_large", $"The extracted text is larger than {o.MaxDocumentMb} MB.");
        }
        var title = string.IsNullOrWhiteSpace(document.Metadata?.Title) ? frontTitle : document.Metadata!.Title!.Trim();
        return new ExtractedContent(text, title, pages, document.MimeType ?? request.MimeType, document.Metadata?.OcrUsed ?? false);
    }

    /// <summary>The page markers xberg inserts (<c>PageConfig.MarkerFormat</c> default).</summary>
    [GeneratedRegex(@"\n*<!-- PAGE (\d+) -->\n*", RegexOptions.CultureInvariant)]
    public static partial Regex PageMarker();

    private static Xberg.ExtractionConfig Config(KnowledgeOptions o, ExtractionRequest request, TimeSpan timeout, bool ocr)
    {
        var maxBytes = (ulong)o.MaxDocumentBytes;
        return new Xberg.ExtractionConfig
        {
            OutputFormat = request.Output == ExtractOutput.Markdown ? new Xberg.OutputFormat.Markdown() : new Xberg.OutputFormat.Plain(),
            UseCache = false,
            Pages = new Xberg.PageConfig { ExtractPages = false, InsertPageMarkers = request.PageMarkers, MarkerFormat = "\n\n<!-- PAGE {page_num} -->\n\n" },
            DisableOcr = !ocr,
            Ocr = ocr ? new Xberg.OcrConfig { Enabled = true, Backend = OcrBackend } : null,
            UseLayoutForMarkdown = false,
            ExtractionTimeoutSecs = (ulong)Math.Max(1, timeout.TotalSeconds),
            MaxConcurrentExtractions = 1,
            // Archive bombs and pathological files (spec 11 §8).
            MaxArchiveDepth = 2,
            MaxEmbeddedFileBytes = Math.Min(maxBytes, 50UL * 1024 * 1024),
            SecurityLimits = new Xberg.SecurityLimits
            {
                MaxArchiveSize = maxBytes,
                MaxCompressionRatio = 100,
                MaxFilesInArchive = 1000,
                MaxNestingDepth = 64,
                MaxEntityLength = 1024 * 1024,
                MaxContentSize = maxBytes,
                MaxIterations = 10_000_000,
                MaxXmlDepth = 256,
                MaxTableCells = 100_000,
                MaxPages = 10_000,
            },
        };
    }

    private static bool DetectOcr(ILogger log)
    {
        try
        {
            var report = Xberg.XbergConverter.Doctor(new Xberg.ExtractionConfig { Ocr = new Xberg.OcrConfig { Enabled = true, Backend = OcrBackend } });
            var check = report.Checks?.FirstOrDefault(c => c.Name == "ocr." + OcrBackend);
            var available = check?.Status == Xberg.ProbeStatus.Pass;
            log.LogInformation("OCR for knowledge ingestion is {State}", available ? "available (tesseract)" : "not available");
            return available;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogInformation(ex, "OCR for knowledge ingestion is not available");
            return false;
        }
    }

    /// <summary>Media types read as UTF-8 text instead of being converted.</summary>
    public static bool IsPlainText(string mimeType) =>
        mimeType.Split(';')[0].Trim().ToLowerInvariant() is "text/markdown" or "text/x-markdown" or "text/plain";

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes.StartsWith("\uFEFF"u8) ? bytes[3..] : bytes);

    /// <summary>xberg reads the name only for type detection; keep the extension, drop folders.</summary>
    private static string? SafeFileName(string? name) => string.IsNullOrWhiteSpace(name) ? null : Path.GetFileName(name.Replace('\\', '/'));

    /// <summary>Removes a leading YAML front matter block (xberg adds one to HTML) and returns its <c>title</c>.</summary>
    private static (string Text, string? Title) StripFrontMatter(string text)
    {
        var trimmed = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!trimmed.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (trimmed, null);
        }
        var end = trimmed.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0 || (end + 4 < trimmed.Length && trimmed[end + 4] != '\n'))
        {
            return (trimmed, null);
        }
        string? title = null;
        foreach (var line in trimmed[4..end].Split('\n'))
        {
            if (line.StartsWith("title:", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim().Trim('"', '\'').Trim();
                title = title.Length == 0 ? null : title;
            }
        }
        return (end + 5 >= trimmed.Length ? "" : trimmed[(end + 5)..], title);
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
        return MultipleBlankLines().Replace(sb.ToString(), "\n\n").Trim() + "\n";
    }

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleBlankLines();

    private static string Describe(Exception ex)
    {
        var message = ex.Message;
        var colon = message.IndexOf(": ", StringComparison.Ordinal);
        return Cut(colon > 0 && colon < 40 ? message[(colon + 2)..] : message);
    }

    private static string Cut(string text) => text.Length <= 500 ? text : text[..500];
}
