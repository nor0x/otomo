using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.OpenUi;
using Otomo.Runtime.Artifacts;

namespace Otomo.Runtime.Outputs;

/// <summary>What a run produced, for its output type's checks (spec 14 §5.2).</summary>
public sealed record OutputValidationContext(OutputType OutputType, string FinalText, IReadOnlyList<RunArtifactVersion> PublishedArtifacts);

/// <summary>Output extracted from the final message (Message delivery), ready to auto-publish as <see cref="FileName"/>.</summary>
public sealed record ExtractedOutput(OutputKind Kind, string Content, string FileName, string MimeType);

public sealed record OutputValidationResult(bool Ok, string? Feedback, ExtractedOutput? Output)
{
    public static OutputValidationResult Valid(ExtractedOutput? output = null) => new(true, null, output);

    public static OutputValidationResult Invalid(string feedback) => new(false, feedback, null);
}

public interface IOutputValidator
{
    /// <summary>Called by RunTask.finish (spec 06 §6.1). Returns ok, or feedback for the model.</summary>
    Task<OutputValidationResult> ValidateAsync(OutputValidationContext ctx, CancellationToken ct);
}

/// <summary>
/// The feedback the model gets when its output does not pass (spec 14 §5.2). The texts are stable (tests pin them) and
/// built only from the output type (trusted) and fixed wording: never from the model's output or a published file, so
/// untrusted content can never come back to the model as an instruction (D16). Positions and schema locations are
/// included only in a sanitized form.
/// </summary>
public static class OutputFeedback
{
    public static string EmptyMarkdown =>
        "Your final answer must be the document itself, in GitHub-flavored markdown, but it was empty. Write the document as your final answer.";

    public static string JsonMissing =>
        "Your final answer must end with exactly one ```json block that holds the result. Add the block and nothing after it.";

    public static string JsonSyntax(long line, long position) => string.Create(CultureInfo.InvariantCulture,
        $"The ```json block in your final answer is not valid JSON (line {line + 1}, position {position + 1}). Fix it and give the whole block again.");

    public static string OpenUiMissing =>
        "Your final answer must contain the deliverable as one ```openui block with an OpenUI program, as Interactive UI describes.";

    public static string OpenUiErrors(string feedback) =>
        "The ```openui block in your final answer cannot be shown. Fix it and give the whole block again.\n" + feedback;

    public static string ChartMissing =>
        "Your final answer must contain the chart as one ```vega-lite block with a Vega-Lite spec (inline the data values).";

    public static string ChartSyntax(long line, long position) => string.Create(CultureInfo.InvariantCulture,
        $"The ```vega-lite block in your final answer is not valid JSON (line {line + 1}, position {position + 1}). Fix it and give the whole spec again.");

    public static string SchemaErrors(string what, IReadOnlyList<string> errors) =>
        $"The {what} in your final answer does not validate against its schema:\n" + string.Join('\n', errors.Select(e => "- " + e))
        + "\nFix these points and give the whole block again.";

    public static string ArtifactMissing(OutputKind kind) => kind switch
    {
        OutputKind.Pdf or OutputKind.Docx or OutputKind.Xlsx or OutputKind.Pptx =>
            $"Your output must include a published .{OutputKinds.Name(kind)} artifact. Use the {OutputKinds.Name(kind)} skill, then call publish_artifact with kind '{OutputKinds.Name(kind)}'.",
        OutputKind.Html =>
            "Your output must include a published HTML page. Write index.html in your workspace, then call publish_artifact with kind 'html'.",
        OutputKind.Code =>
            "Your output must include a published code project. Build it in a folder of your workspace, then call publish_artifact with kind 'code' and the folder in paths.",
        _ => $"Your output must include a published {OutputKinds.Name(kind)} artifact. Call publish_artifact with kind '{OutputKinds.Name(kind)}'.",
    };

    public static string MimeTypeMissing(OutputKind kind, IReadOnlyList<string> allowed) =>
        $"The published {OutputKinds.Name(kind)} artifact must contain a file of type {string.Join(" or ", allowed)}. Publish a new version that does.";

    public static string BrokenFile(OutputKind kind) => kind switch
    {
        OutputKind.Pdf => "The published PDF is not a valid PDF file. Create it again with the pdf skill and publish it again with the same artifactId.",
        _ => $"The published .{OutputKinds.Name(kind)} file does not open as {Describe(kind)}. Create it again with the {OutputKinds.Name(kind)} skill and publish it again with the same artifactId.",
    };

    private static string Describe(OutputKind kind) => kind switch
    {
        OutputKind.Docx => "a Word document",
        OutputKind.Xlsx => "an Excel workbook",
        OutputKind.Pptx => "a PowerPoint deck",
        _ => "a valid file",
    };
}

/// <summary>
/// Checks a run's output against its output type (spec 14 §5.2). Message delivery: extracts the output from the final
/// assistant message and checks JSON syntax and, with <see cref="OutputValidation.ValidateJsonSchema"/>, the schema (the
/// output type's, or the bundled Vega-Lite schema for charts). Artifact delivery: a version of the output kind published
/// during the run, with a file of an allowed type; office files must open (zip with the main part) and PDFs start with
/// <c>%PDF</c>. The checks read data; they never change tools, approvals or block lists.
/// </summary>
public sealed partial class OutputValidator(IFileService? files = null) : IOutputValidator
{
    public const int MaxSchemaErrors = 5;

    /// <summary>Office and PDF files larger than this are not opened for the structure check.</summary>
    public const long MaxInspectBytes = 200L * 1024 * 1024;

    private static readonly Lazy<(JsonSchema Schema, string Text)> VegaLiteSchema = new(LoadVegaLite);

    [GeneratedRegex(@"```[ \t]*([A-Za-z0-9_+\-]*)[^\n]*\n(.*?)(?:\n[ \t]*```|$(?![\s\S]))", RegexOptions.Singleline)]
    private static partial Regex FencePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_\-.$]{1,80}$")]
    private static partial Regex SafeSegment();

    public async Task<OutputValidationResult> ValidateAsync(OutputValidationContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var type = ctx.OutputType;
        return type.Validation.Delivery == OutputDelivery.Message
            ? ValidateMessage(type, ctx.FinalText ?? "")
            : await ValidateArtifactsAsync(type, ctx.PublishedArtifacts, ct);
    }

    // ---------- Message delivery ----------

    private static OutputValidationResult ValidateMessage(OutputType type, string text)
    {
        switch (type.Kind)
        {
            case OutputKind.Json:
                {
                    var block = LastBlock(text, "json") ?? (IsJson(text.Trim()) ? text.Trim() : null);
                    if (block is null)
                    {
                        return OutputValidationResult.Invalid(OutputFeedback.JsonMissing);
                    }
                    return CheckJson(type, block, "JSON", OutputFeedback.JsonSyntax, Schema(type), "data.json", "application/json");
                }
            case OutputKind.Chart:
                {
                    var block = LastBlock(text, "vega-lite") ?? LastBlock(text, "vegalite") ?? LastVegaLiteJson(text);
                    if (block is null)
                    {
                        return OutputValidationResult.Invalid(OutputFeedback.ChartMissing);
                    }
                    return CheckJson(type, block, "Vega-Lite spec", OutputFeedback.ChartSyntax, type.Validation.ValidateJsonSchema ? VegaLiteSchema.Value : null,
                        OutputKinds.DefaultFileName(OutputKind.Chart), OutputKinds.VegaLiteMimeType);
                }
            case OutputKind.OpenUi:
                {
                    // Spec 27 §5.4: the last openui block is the deliverable, checked as an artifact program.
                    var blocks = OpenUiFences.Extract(text);
                    if (blocks.Count == 0)
                    {
                        return OutputValidationResult.Invalid(OutputFeedback.OpenUiMissing);
                    }
                    var program = blocks[^1].Program;
                    var result = new OpenUiValidator().Validate(program, OpenUiContext.Artifact);
                    return result.IsValid
                        ? OutputValidationResult.Valid(new ExtractedOutput(OutputKind.OpenUi, program, OutputKinds.OpenUiEntry, OutputKinds.OpenUiMimeType))
                        : OutputValidationResult.Invalid(OutputFeedback.OpenUiErrors(OpenUiFeedback.Format(result.Errors.Select(e => (0, e)))));
                }
            case OutputKind.Custom when type.Validation.ValidateJsonSchema:
                {
                    var block = LastBlock(text, "json") ?? (IsJson(text.Trim()) ? text.Trim() : null);
                    if (block is null)
                    {
                        return OutputValidationResult.Invalid(OutputFeedback.JsonMissing);
                    }
                    return CheckJson(type, block, "JSON", OutputFeedback.JsonSyntax, Schema(type), "data.json", "application/json");
                }
            default:
                {
                    var content = text.Trim();
                    if (content.Length == 0)
                    {
                        return OutputValidationResult.Invalid(OutputFeedback.EmptyMarkdown);
                    }
                    return type.Kind == OutputKind.Markdown
                        ? OutputValidationResult.Valid(new ExtractedOutput(OutputKind.Markdown, content, OutputKinds.DefaultFileName(OutputKind.Markdown), "text/markdown"))
                        : OutputValidationResult.Valid(new ExtractedOutput(type.Kind, content, "content.txt", "text/plain"));
                }
        }
    }

    private static OutputValidationResult CheckJson(
        OutputType type, string block, string what, Func<long, long, string> syntax, (JsonSchema Schema, string Text)? schema, string fileName, string mimeType)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(block);
        }
        catch (JsonException ex)
        {
            return OutputValidationResult.Invalid(syntax(ex.LineNumber ?? 0, ex.BytePositionInLine ?? 0));
        }
        if (schema is not null)
        {
            var errors = SchemaErrors(schema.Value.Schema, node, schema.Value.Text);
            if (errors.Count > 0)
            {
                return OutputValidationResult.Invalid(OutputFeedback.SchemaErrors(what, errors));
            }
        }
        return OutputValidationResult.Valid(new ExtractedOutput(type.Kind, block.Trim(), fileName, mimeType));
    }

    /// <summary>Keywords whose messages list the instance's own property names: never shown (D16).</summary>
    private static readonly HashSet<string> EchoingKeywords = new(StringComparer.Ordinal)
    {
        "properties", "additionalProperties", "patternProperties", "unevaluatedProperties", "dependentSchemas", "propertyNames", "items",
        "prefixItems", "additionalItems", "unevaluatedItems", "contains",
    };

    private static readonly HashSet<string> CompositeKeywords = new(StringComparer.Ordinal) { "anyOf", "oneOf", "allOf", "not", "if", "then", "else", "$ref" };

    /// <summary>
    /// Schema errors as "location: message (keyword)" lines, the most specific first. Only schema-side text is shown:
    /// keywords whose messages name the instance's properties are dropped, and a location keeps only array indices and
    /// property names the schema itself defines (others become <c>*</c>).
    /// </summary>
    internal static List<string> SchemaErrors(JsonSchema schema, JsonNode? instance, string schemaText)
    {
        var element = JsonSerializer.SerializeToElement(instance);
        var result = schema.Evaluate(element, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid)
        {
            return [];
        }
        var found = new List<(int Depth, bool Composite, string Line)>();
        foreach (var detail in (result.Details ?? []).Prepend(result))
        {
            if (detail.Errors is not { Count: > 0 } errors)
            {
                continue;
            }
            var segments = detail.InstanceLocation.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);
            var where = segments.Length == 0 ? "the root" : "/" + string.Join('/', segments.Select(seg => Location(seg, schemaText)));
            foreach (var (keyword, message) in errors)
            {
                if (EchoingKeywords.Contains(keyword))
                {
                    continue;
                }
                var line = $"{where}: {Clean(message)} ({keyword})";
                if (found.All(f => f.Line != line))
                {
                    found.Add((segments.Length, CompositeKeywords.Contains(keyword), line));
                }
            }
        }
        var lines = found.OrderBy(f => f.Composite).ThenByDescending(f => f.Depth).Select(f => f.Line).Take(MaxSchemaErrors).ToList();
        return lines.Count > 0 ? lines : ["the root: does not match the schema"];
    }

    private static string Location(string segment, string schemaText) =>
        segment.All(char.IsAsciiDigit) || (SafeSegment().IsMatch(segment) && schemaText.Contains($"\"{segment}\"", StringComparison.Ordinal)) ? segment : "*";

    private static string Clean(string message)
    {
        var text = new string([.. message.Where(c => !char.IsControl(c))]).Trim();
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    private static (JsonSchema, string)? Schema(OutputType type) =>
        type.Validation.ValidateJsonSchema && !string.IsNullOrWhiteSpace(type.JsonSchema) ? (JsonSchema.FromText(type.JsonSchema), type.JsonSchema) : null;

    /// <summary>The content of the last fenced block with this language tag.</summary>
    internal static string? LastBlock(string text, string language)
    {
        string? found = null;
        foreach (Match m in FencePattern().Matches(text))
        {
            if (string.Equals(m.Groups[1].Value, language, StringComparison.OrdinalIgnoreCase))
            {
                found = m.Groups[2].Value;
            }
        }
        return found;
    }

    /// <summary>The last ```json block whose <c>$schema</c> names Vega-Lite.</summary>
    private static string? LastVegaLiteJson(string text)
    {
        string? found = null;
        foreach (Match m in FencePattern().Matches(text))
        {
            if (string.Equals(m.Groups[1].Value, "json", StringComparison.OrdinalIgnoreCase)
                && m.Groups[2].Value.Contains("vega-lite", StringComparison.OrdinalIgnoreCase)
                && TryParseObject(m.Groups[2].Value) is { } obj
                && obj["$schema"]?.GetValueKind() == JsonValueKind.String
                && obj["$schema"]!.GetValue<string>().Contains("vega-lite", StringComparison.OrdinalIgnoreCase))
            {
                found = m.Groups[2].Value;
            }
        }
        return found;
    }

    private static JsonObject? TryParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsJson(string text)
    {
        if (text.Length == 0 || text[0] is not ('{' or '['))
        {
            return false;
        }
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (JsonSchema, string) LoadVegaLite()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Otomo.Runtime.Outputs.vega-lite-v6.schema.json")
            ?? throw new InvalidOperationException("The Vega-Lite schema resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        return (JsonSchema.FromText(text), text);
    }

    // ---------- Artifact delivery ----------

    private async Task<OutputValidationResult> ValidateArtifactsAsync(OutputType type, IReadOnlyList<RunArtifactVersion> published, CancellationToken ct)
    {
        var version = published.LastOrDefault(v => v.Kind == type.Kind);
        if (version is null)
        {
            return OutputValidationResult.Invalid(OutputFeedback.ArtifactMissing(type.Kind));
        }
        var allowed = type.Validation.AllowedMimeTypes;
        if (allowed.Length > 0 && !version.Files.Any(f => allowed.Any(a => Matches(a, f.MimeType))))
        {
            return OutputValidationResult.Invalid(OutputFeedback.MimeTypeMissing(type.Kind, allowed));
        }
        if (files is not null && (OutputKinds.IsOffice(type.Kind) || type.Kind == OutputKind.Pdf))
        {
            var mime = OutputKinds.MimeTypeOf(type.Kind)!;
            var main = version.Files.FirstOrDefault(f => f.MimeType == mime);
            if (main is null)
            {
                return OutputValidationResult.Invalid(OutputFeedback.MimeTypeMissing(type.Kind, [mime]));
            }
            if (!await OpensAsync(type.Kind, main, ct))
            {
                return OutputValidationResult.Invalid(OutputFeedback.BrokenFile(type.Kind));
            }
        }
        return OutputValidationResult.Valid();
    }

    internal static bool Matches(string pattern, string mimeType)
    {
        var type = mimeType.Split(';')[0].Trim();
        return pattern.EndsWith("/*", StringComparison.Ordinal)
            ? type.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(pattern, type, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> OpensAsync(OutputKind kind, ArtifactFile file, CancellationToken ct)
    {
        if (file.SizeBytes > MaxInspectBytes)
        {
            return true; // too large to inspect here; the preview shows whether it opens
        }
        var (_, content) = await files!.OpenAsync(file.FileId, ct);
        await using (content)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            return IsValidFile(kind, buffer.ToArray());
        }
    }

    /// <summary>A PDF starts with <c>%PDF</c>; an office file is a zip with <c>[Content_Types].xml</c> and its main part.</summary>
    public static bool IsValidFile(OutputKind kind, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (kind == OutputKind.Pdf)
        {
            return content.Length >= 5 && content.AsSpan(0, 5).SequenceEqual("%PDF-"u8);
        }
        var mainPart = kind switch
        {
            OutputKind.Docx => "word/document.xml",
            OutputKind.Xlsx => "xl/workbook.xml",
            OutputKind.Pptx => "ppt/presentation.xml",
            _ => null,
        };
        if (mainPart is null)
        {
            return true;
        }
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            return zip.GetEntry("[Content_Types].xml") is not null && zip.GetEntry(mainPart) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
