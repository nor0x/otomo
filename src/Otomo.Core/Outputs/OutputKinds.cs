using System.Globalization;
using System.Text;
using Otomo.Core.Entities;

namespace Otomo.Core.Outputs;

/// <summary>Facts about output kinds and output types that several areas share (spec 14 §3, §4).</summary>
public static class OutputKinds
{
    /// <summary>The kind as the model and the API write it: <c>markdown</c>, <c>docx</c>, ...</summary>
    public static string Name(OutputKind kind) => kind.ToString().ToLowerInvariant();

    public static bool TryParse(string? value, out OutputKind kind)
    {
        kind = default;
        return !string.IsNullOrWhiteSpace(value)
            && !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            && Enum.TryParse(value.Trim(), ignoreCase: true, out kind)
            && Enum.IsDefined(kind);
    }

    /// <summary>Kinds whose result is files: they cannot arrive inside a message (spec 14 §4.1).</summary>
    public static bool NeedsArtifactDelivery(OutputKind kind) =>
        kind is OutputKind.Code or OutputKind.Html or OutputKind.Pdf or OutputKind.Docx or OutputKind.Xlsx or OutputKind.Pptx;

    /// <summary>Office kinds get a PDF preview made with LibreOffice (spec 14 §5.4).</summary>
    public static bool IsOffice(OutputKind kind) => kind is OutputKind.Docx or OutputKind.Xlsx or OutputKind.Pptx;

    /// <summary>The media type of a file of this kind, when the kind fixes it.</summary>
    public static string? MimeTypeOf(OutputKind kind) => kind switch
    {
        OutputKind.Markdown => "text/markdown",
        OutputKind.Json => "application/json",
        OutputKind.Chart => VegaLiteMimeType,
        OutputKind.Html => "text/html",
        OutputKind.Pdf => "application/pdf",
        OutputKind.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        OutputKind.Xlsx => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        OutputKind.Pptx => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        OutputKind.OpenUi => OpenUiMimeType,
        _ => null,
    };

    /// <summary>The registered media type of Vega-Lite specs (any version).</summary>
    public const string VegaLiteMimeType = "application/vnd.vegalite+json";

    /// <summary>The media type of an OpenUI Lang program, <c>index.oui</c> (spec 27 §4.2).</summary>
    public const string OpenUiMimeType = "text/x-openui; charset=utf-8";

    /// <summary>The entry file of an <c>openui</c> artifact (spec 27 §4.2).</summary>
    public const string OpenUiEntry = "index.oui";

    /// <summary>The file name of inline content published without one.</summary>
    public static string DefaultFileName(OutputKind kind) => kind switch
    {
        OutputKind.Markdown => "document.md",
        OutputKind.Json => "data.json",
        OutputKind.Chart => "chart.vl.json",
        OutputKind.Html => "index.html",
        OutputKind.OpenUi => OpenUiEntry,
        _ => "content.txt",
    };
}

/// <summary>Names an output type's template folder in the sandbox (spec 14 §5.3).</summary>
public static class OutputTemplates
{
    /// <summary>Templates live in the sandbox user's home (sandboxd expands <c>~</c>).</summary>
    public const string Root = "~/.otomo/templates";

    /// <summary>The sync manifest: slug → template file hash.</summary>
    public const string Manifest = Root + "/.manifest.json";

    public const int MaxSlugLength = 48;

    /// <summary>
    /// The folder name: the output type's name in lower case, letters and digits kept and everything else turned into
    /// single hyphens (<c>Weekly status report</c> → <c>weekly-status-report</c>). Names without a letter or digit use
    /// the last 8 hex digits of the ID.
    /// </summary>
    public static string Slug(OutputType outputType)
    {
        ArgumentNullException.ThrowIfNull(outputType);
        return Slug(outputType.Name, outputType.Id);
    }

    public static string Slug(string name, Guid id)
    {
        ArgumentNullException.ThrowIfNull(name);
        var sb = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(c);
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxSlugLength)
        {
            slug = slug[..MaxSlugLength].TrimEnd('-');
        }
        return slug.Length > 0 ? slug : "type-" + id.ToString("N")[^8..];
    }

    /// <summary>The folder as the agent sees it, e.g. <c>~/.otomo/templates/weekly-status-report</c>.</summary>
    public static string Folder(string slug) => $"{Root}/{slug}";
}
