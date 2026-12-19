using System.Collections.Frozen;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Fluid;
using Fluid.Values;

namespace Otomo.Server.Home;

/// <summary>A script block a template uses: its reference as written and where.</summary>
public sealed record HomeTemplateBlockUse(string Type, int Line, int Column);

/// <summary>What checking a template found.</summary>
public sealed record HomeTemplateResult(
    IReadOnlyList<HomePackIssue> Errors,
    IReadOnlyList<HomePackIssue> Warnings,
    IReadOnlyList<HomePackIssue> Removed,
    IReadOnlyList<HomeTemplateBlockUse> ScriptBlocks);

/// <summary>
/// Checks a template design (spec 26 §5.5, §8.2, D70): only the Liquid tags and filters of <c>homeApi</c> 1; Liquid only in
/// text and attribute values; the template parses and renders against home data; and what the allow-list would remove
/// (elements, attributes, URLs, CSS in <c>style</c>) is reported with its line. Built-in blocks must exist and get known
/// options; the script blocks used are returned for the caller to resolve.
/// </summary>
public static partial class HomeTemplate
{
    /// <summary>Stands for every character of a Liquid tag or output while the markup is checked.</summary>
    private const char Mask = '';

    private static readonly FluidParser Parser = new();
    private static readonly Lazy<TemplateOptions> RenderOptions = new(BuildOptions);
    private static readonly Lazy<AllowList> Allowed = new(() => AllowList.From(HomeCatalog.AllowList));

    private static readonly FrozenSet<string> Routes = FrozenSet.Create(StringComparer.Ordinal,
        "agent", "agent.chat", "agent.computer", "agent.profile", "thread", "artifact", "inbox", "library", "jobs", "job", "knowledge", "knowledgeBase", "settings");

    public static async Task<HomeTemplateResult> CheckAsync(
        string file, string source, JsonElement data, JsonElement? options, IReadOnlySet<string> files, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(files);
        var errors = new List<HomePackIssue>();
        var warnings = new List<HomePackIssue>();
        var removed = new List<HomePackIssue>();
        var blocks = new List<HomeTemplateBlockUse>();
        var lines = new LineIndex(source);

        var segments = Segments(source);
        foreach (var segment in segments)
        {
            var (line, column) = lines.At(segment.Start);
            if (segment.Tag is { } tag && !HomeCatalog.Tags.Contains(tag))
            {
                errors.Add(new HomePackIssue(file, "liquid_tag", $"The Liquid tag '{tag}' is not available in home templates (allowed: if, unless, case, for, assign, capture, comment, raw).", line, column));
            }
            var text = StringLiteral().Replace(source[segment.Start..segment.End], "\"\"");
            foreach (Match filter in FilterName().Matches(text))
            {
                if (!HomeCatalog.Filters.Contains(filter.Groups[1].Value))
                {
                    errors.Add(new HomePackIssue(file, "liquid_filter", $"The filter '{filter.Groups[1].Value}' is not available in home templates.", line, column));
                }
            }
        }

        if (!Parser.TryParse(source, out var template, out var parseError))
        {
            var at = ErrorPosition().Match(parseError ?? "");
            errors.Add(new HomePackIssue(file, "liquid_syntax", FirstLine(parseError),
                at.Success ? int.Parse(at.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                at.Success ? int.Parse(at.Groups[2].Value, CultureInfo.InvariantCulture) : null));
        }
        else if (errors.Count == 0)
        {
            try
            {
                await template.RenderAsync(Context(data, options, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add(new HomePackIssue(file, "liquid_render", $"The template fails to render with the home data: {FirstLine(ex.Message)}"));
            }
        }

        CheckMarkup(file, Masked(source, segments), files, errors, warnings, removed, blocks);
        return new HomeTemplateResult(errors, warnings, removed, blocks);
    }

    /// <summary>
    /// Renders a template with home data and design options, escaping output as the SPA does. The SPA renders templates
    /// for the user; this is how the server checks that Fluid and liquidjs agree (the conformance fixtures of HD-07).
    /// <c>relative_time</c> and <c>status_label</c> give the validator's stand-ins.
    /// </summary>
    public static async Task<string> RenderAsync(string source, JsonElement data, JsonElement? options, CancellationToken ct)
    {
        if (!Parser.TryParse(source, out var template, out var error))
        {
            throw new InvalidOperationException(error);
        }
        return await template.RenderAsync(Context(data, options, ct), HtmlEncoder.Default);
    }

    private static TemplateContext Context(JsonElement data, JsonElement? options, CancellationToken ct)
    {
        var model = ToModel(data) as Dictionary<string, object?> ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        model["options"] = options is { } o ? ToModel(o) : new Dictionary<string, object?>(StringComparer.Ordinal);
        return new TemplateContext(model, RenderOptions.Value) { MaxSteps = 1_000_000, MaxOutputSize = 4 * 1024 * 1024, CancellationToken = ct };
    }

    // ---- Liquid ----

    private readonly record struct Segment(int Start, int End, string? Tag);

    /// <summary>The Liquid outputs and tags of a template; the content of <c>raw</c> blocks is text.</summary>
    private static List<Segment> Segments(string source)
    {
        var result = new List<Segment>();
        var i = 0;
        while (i < source.Length - 1)
        {
            var open = source.IndexOf('{', i);
            if (open < 0 || open == source.Length - 1)
            {
                break;
            }
            var next = source[open + 1];
            if (next is not ('{' or '%'))
            {
                i = open + 1;
                continue;
            }
            var close = source.IndexOf(next == '{' ? "}}" : "%}", open + 2, StringComparison.Ordinal);
            var end = close < 0 ? source.Length : close + 2;
            string? tag = null;
            if (next == '%')
            {
                var name = TagName().Match(source, open);
                tag = name.Success ? name.Groups[1].Value : "";
                if (tag == "raw")
                {
                    var endRaw = EndRaw().Match(source, end);
                    result.Add(new Segment(open, end, tag));
                    if (endRaw.Success)
                    {
                        result.Add(new Segment(endRaw.Index, endRaw.Index + endRaw.Length, "endraw"));
                        i = endRaw.Index + endRaw.Length;
                        continue;
                    }
                    i = end;
                    continue;
                }
            }
            result.Add(new Segment(open, end, tag));
            i = end;
        }
        return result;
    }

    private static string Masked(string source, List<Segment> segments)
    {
        var chars = source.ToCharArray();
        foreach (var segment in segments)
        {
            for (var k = segment.Start; k < segment.End; k++)
            {
                if (chars[k] is not ('\n' or '\r'))
                {
                    chars[k] = Mask;
                }
            }
        }
        return new string(chars);
    }

    /// <summary>
    /// Fluid with strict filters and stand-ins for otomo's filters: checking needs their names and that they run, not their
    /// exact output, which the SPA renders (HD-07).
    /// </summary>
    private static TemplateOptions BuildOptions()
    {
        var builder = new TemplateOptionsBuilder().WithStrictFilters(true);
        builder.AddFilter("relative_time", (input, _, _) => Text(input.IsNil() ? "" : "a while ago"));
        builder.AddFilter("duration", (input, _, context) =>
        {
            var seconds = (long)Math.Max(0, input.ToNumberValue(context));
            return Text(TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture));
        });
        builder.AddFilter("status_label", (input, _, context) => Text(input.ToStringValue(context) switch
        {
            "WaitingForInput" => "Waiting",
            var other => other,
        }));
        builder.AddFilter("number_short", (input, _, context) =>
        {
            var n = input.ToNumberValue(context);
            return Text(Math.Abs(n) switch
            {
                >= 1_000_000 => (n / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture) + "M",
                >= 1_000 => (n / 1_000).ToString("0.#", CultureInfo.InvariantCulture) + "k",
                _ => n.ToString("0.##", CultureInfo.InvariantCulture),
            });
        });
        builder.AddFilter("money", (input, arguments, context) =>
        {
            var currency = arguments.Count > 0 ? arguments.At(0).ToStringValue(context) : "USD";
            return Text($"{input.ToNumberValue(context).ToString("0.00", CultureInfo.InvariantCulture)} {currency}");
        });
        builder.AddFilter("agent", async (input, _, context) =>
        {
            var wanted = input.ToStringValue(context);
            // The home data is the model, not a local variable.
            var agents = context.GetValue("agents");
            if (agents.IsNil() && context.Model is { } model)
            {
                agents = await model.GetValueAsync("agents", context);
            }
            await foreach (var agent in agents.EnumerateAsync(context))
            {
                var id = (await agent.GetValueAsync("id", context)).ToStringValue(context);
                var slug = (await agent.GetValueAsync("slug", context)).ToStringValue(context);
                if (id == wanted || "@" + slug == wanted || slug == wanted)
                {
                    return agent;
                }
            }
            return NilValue.Instance;
        });
        return builder.Build();
    }

    private static ValueTask<FluidValue> Text(string value) => ValueTask.FromResult(StringValue.Create(value));

    /// <summary>Home data as plain dictionaries, lists and values for Fluid.</summary>
    private static object? ToModel(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Where(p => !p.Name.StartsWith('$')).ToDictionary(p => p.Name, p => ToModel(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Select(ToModel).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    // ---- Markup ----

    private static void CheckMarkup(
        string file, string masked, IReadOnlySet<string> files,
        List<HomePackIssue> errors, List<HomePackIssue> warnings, List<HomePackIssue> removed, List<HomeTemplateBlockUse> blocks)
    {
        var lines = new LineIndex(masked);
        foreach (Match match in LiquidTagName().Matches(masked))
        {
            var (line, column) = lines.At(match.Index);
            errors.Add(new HomePackIssue(file, "liquid_in_markup", "Liquid is allowed only in text and attribute values, not in a tag name.", line, column));
        }

        var parser = new HtmlParser(new HtmlParserOptions { IsKeepingSourceReferences = true });
        using var document = parser.ParseDocument(masked);
        var allowed = Allowed.Value;
        foreach (var element in Roots(document))
        {
            Check(element);
        }

        void Check(IElement element)
        {
            var (line, column) = Position(element);
            var name = element.LocalName.ToLowerInvariant();
            var svg = element.NamespaceUri == "http://www.w3.org/2000/svg";
            if (element.Attributes.Any(a => a.Name.Contains(Mask, StringComparison.Ordinal)))
            {
                errors.Add(new HomePackIssue(file, "liquid_in_markup", $"Liquid is allowed only in attribute values, not in an attribute name of <{name}>.", line, column));
            }
            if (name is "style" or "script" && element.TextContent.Contains(Mask, StringComparison.Ordinal))
            {
                errors.Add(new HomePackIssue(file, "liquid_in_markup", $"Liquid is not allowed inside <{name}>.", line, column));
            }
            if (!(svg ? allowed.SvgElements : allowed.Elements).Contains(name))
            {
                removed.Add(new HomePackIssue(file, "html_removed", $"Removed <{name}> and what it contains.", line, column));
                return;
            }
            foreach (var attribute in element.Attributes.ToList())
            {
                CheckAttribute(element, name, svg, attribute.Name.ToLowerInvariant(), attribute.Value, line, column);
            }
            if (name == "otomo-block")
            {
                CheckBlock(element, line, column);
            }
            else if (name == "otomo-link")
            {
                var to = element.GetAttribute("to");
                var href = element.GetAttribute("href");
                if (to is not null && !to.Contains(Mask, StringComparison.Ordinal) && !Routes.Contains(to))
                {
                    errors.Add(new HomePackIssue(file, "unknown_route", $"<otomo-link to=\"{to}\">: known routes are {string.Join(", ", Routes)}.", line, column));
                }
                if (to is null && href is null)
                {
                    errors.Add(new HomePackIssue(file, "missing_attribute", "<otomo-link> needs to=\"…\" or href=\"https://…\".", line, column));
                }
            }
            foreach (var child in element.Children)
            {
                Check(child);
            }
        }

        void CheckAttribute(IElement element, string name, bool svg, string attribute, string value, int line, int column)
        {
            if (attribute.StartsWith("on", StringComparison.Ordinal))
            {
                removed.Add(new HomePackIssue(file, "html_removed", $"Removed the event handler {attribute} of <{name}>.", line, column));
                return;
            }
            var custom = allowed.Custom.Contains(name);
            var known = custom && AttributeName().IsMatch(attribute)
                || allowed.Global.Contains(attribute)
                || allowed.Prefixes.Any(p => attribute.StartsWith(p, StringComparison.Ordinal))
                || (svg ? allowed.SvgAttributes.Contains(attribute.Replace("xlink:", "", StringComparison.Ordinal)) : allowed.ElementAttributes.TryGetValue(name, out var own) && own.Contains(attribute));
            if (!known)
            {
                removed.Add(new HomePackIssue(file, "html_removed", $"Removed the attribute {attribute} of <{name}>.", line, column));
                return;
            }
            var dynamic = value.Contains(Mask, StringComparison.Ordinal);
            var key = $"{name}/{attribute.Replace("xlink:", "", StringComparison.Ordinal)}";
            if (allowed.ForbiddenValues.TryGetValue(key, out var forbidden) && forbidden.Contains(value.Trim().ToLowerInvariant()))
            {
                removed.Add(new HomePackIssue(file, "html_removed", $"Removed {attribute}=\"{value}\" of <{name}>.", line, column));
                return;
            }
            if (svg && attribute.EndsWith("href", StringComparison.Ordinal) && name != "use")
            {
                removed.Add(new HomePackIssue(file, "html_removed", $"Removed the attribute {attribute} of <{name}>: only <use> may link, inside the document.", line, column));
                return;
            }
            if (allowed.Urls.TryGetValue(key, out var schemes) && !dynamic)
            {
                var urls = attribute == "srcset"
                    ? value.Split(',').Select(c => c.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "")
                    : [value.Trim()];
                foreach (var url in urls)
                {
                    if (!schemes.Any(s => url.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
                    {
                        removed.Add(new HomePackIssue(file, "html_removed", $"Removed {attribute}=\"{Short(url)}\" of <{name}>: allowed are {string.Join(", ", schemes)} URLs.", line, column));
                    }
                    else if (url.StartsWith("asset:", StringComparison.Ordinal) && !files.Contains(url["asset:".Length..]))
                    {
                        errors.Add(new HomePackIssue(file, "missing_file", $"{url} is not a file of the pack.", line, column));
                    }
                }
            }
            if (attribute == "style")
            {
                var css = HomeCss.SanitizeDeclarations(value.Replace(Mask, '0'), file, line: line, column: column);
                removed.AddRange(css.Removed.Select(r => r with { Message = $"In the style of <{name}>: {r.Message}", Line = line, Column = column }));
            }
        }

        void CheckBlock(IElement element, int line, int column)
        {
            var type = element.GetAttribute("type");
            if (string.IsNullOrWhiteSpace(type))
            {
                errors.Add(new HomePackIssue(file, "missing_attribute", "<otomo-block> needs a type.", line, column));
                return;
            }
            if (type.Contains(Mask, StringComparison.Ordinal))
            {
                warnings.Add(new HomePackIssue(file, "dynamic_block", "The block type comes from Liquid, so it can only be checked when the page shows it.", line, column));
                return;
            }
            if (type.StartsWith("script:", StringComparison.Ordinal))
            {
                blocks.Add(new HomeTemplateBlockUse(type, line, column));
                return;
            }
            if (!HomeCatalog.Blocks.TryGetValue(type, out var block))
            {
                errors.Add(new HomePackIssue(file, "unknown_block", $"There is no built-in block '{type}'. Known: {string.Join(", ", HomeCatalog.Blocks.Keys)}.", line, column));
                return;
            }
            foreach (var attribute in element.Attributes)
            {
                var option = ToCamel(attribute.Name);
                if (!HomeCatalog.CommonBlockAttributes.Contains(attribute.Name) && !attribute.Name.StartsWith("data-", StringComparison.Ordinal)
                    && !attribute.Name.StartsWith("aria-", StringComparison.Ordinal) && !block.OptionNames.Contains(option))
                {
                    warnings.Add(new HomePackIssue(file, "unknown_option", $"The block '{type}' has no option '{attribute.Name}'.", line, column));
                }
            }
        }
    }

    /// <summary>The elements the template wrote: the body's, and the ones the HTML parser moved into the head.</summary>
    private static IEnumerable<IElement> Roots(AngleSharp.Html.Dom.IHtmlDocument document)
    {
        foreach (var element in document.Head?.Children ?? Enumerable.Empty<IElement>())
        {
            yield return element;
        }
        foreach (var element in document.Body?.Children ?? Enumerable.Empty<IElement>())
        {
            yield return element;
        }
    }

    private static (int Line, int Column) Position(IElement element)
    {
        for (var current = element; current is not null; current = current.ParentElement)
        {
            if (current.SourceReference is { } source)
            {
                return (source.Position.Line, source.Position.Column);
            }
        }
        return (1, 1);
    }

    /// <summary><c>agent-size</c> → <c>agentSize</c>: block options are camelCase, HTML attributes are lowercase.</summary>
    private static string ToCamel(string attribute)
    {
        var parts = attribute.Split('-');
        return parts[0] + string.Concat(parts.Skip(1).Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string FirstLine(string? text) => (text ?? "").Split('\n')[0].Trim();

    private static string Short(string text) => text.Length > 60 ? text[..60] + "…" : text;

    private sealed class LineIndex(string text)
    {
        private readonly int[] _starts = [0, .. text.Select((c, i) => (c, i)).Where(p => p.c == '\n').Select(p => p.i + 1)];

        public (int Line, int Column) At(int offset)
        {
            var index = Array.BinarySearch(_starts, offset);
            var line = index >= 0 ? index : ~index - 1;
            return (line + 1, offset - _starts[line] + 1);
        }
    }

    private sealed record AllowList(
        FrozenSet<string> Elements,
        FrozenSet<string> SvgElements,
        FrozenSet<string> Global,
        IReadOnlyList<string> Prefixes,
        FrozenDictionary<string, FrozenSet<string>> ElementAttributes,
        FrozenSet<string> SvgAttributes,
        FrozenDictionary<string, string[]> Urls,
        FrozenSet<string> Custom,
        FrozenDictionary<string, FrozenSet<string>> ForbiddenValues)
    {
        public static AllowList From(JsonElement json)
        {
            static FrozenSet<string> Set(JsonElement list) => list.EnumerateArray().Select(e => e.GetString()!.ToLowerInvariant()).ToFrozenSet(StringComparer.Ordinal);
            return new AllowList(
                Set(json.GetProperty("elements")),
                Set(json.GetProperty("svgElements")),
                Set(json.GetProperty("globalAttributes")),
                [.. json.GetProperty("attributePrefixes").EnumerateArray().Select(e => e.GetString()!)],
                json.GetProperty("elementAttributes").EnumerateObject().ToFrozenDictionary(p => p.Name, p => Set(p.Value), StringComparer.Ordinal),
                Set(json.GetProperty("svgAttributes")),
                json.GetProperty("urlAttributes").EnumerateObject().ToFrozenDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.GetString()!).ToArray(), StringComparer.Ordinal),
                json.GetProperty("customElements").EnumerateObject().Select(p => p.Name).ToFrozenSet(StringComparer.Ordinal),
                json.GetProperty("forbiddenAttributeValues").EnumerateObject().ToFrozenDictionary(p => p.Name, p => Set(p.Value), StringComparer.Ordinal));
        }
    }

    [GeneratedRegex(@"\{%-?\s*([A-Za-z_]\w*)")]
    private static partial Regex TagName();

    [GeneratedRegex(@"\{%-?\s*endraw\s*-?%\}")]
    private static partial Regex EndRaw();

    [GeneratedRegex("\"[^\"]*\"|'[^']*'")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"\|\s*([A-Za-z_]\w*)")]
    private static partial Regex FilterName();

    [GeneratedRegex(@"\((\d+):(\d+)\)")]
    private static partial Regex ErrorPosition();

    [GeneratedRegex("<\\s*/?\\s*")]
    private static partial Regex LiquidTagName();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,40}$")]
    private static partial Regex AttributeName();
}
