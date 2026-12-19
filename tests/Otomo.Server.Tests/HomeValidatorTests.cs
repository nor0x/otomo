using System.Text;
using Otomo.Server.Home;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 26 HD-03: the pack validator with a fixture per rule. Grid rules and block options, references to installed
/// packs, templates (Liquid tags and filters, parse and render, Liquid only in text and attribute values, every element
/// and attribute the allow-list removes), CSS (every construct §8.1 removes, scoping, keyframes), token values and
/// contrast. Issues carry path, line and column.
/// </summary>
public sealed class HomeValidatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const long MaxBytes = 25 * 1024 * 1024;

    /// <summary>A local pack: the manifest follows the files.</summary>
    private static Dictionary<string, byte[]> Local(Dictionary<string, string> files)
    {
        var bytes = files.ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Value), StringComparer.Ordinal);
        bytes[HomePackPaths.Manifest] = HomePackValidator.LocalManifest(bytes);
        return bytes;
    }

    private static Task<HomePackValidation> ValidateAsync(Dictionary<string, string> files, HomePackResolver? resolver = null) =>
        HomePackValidator.ValidateAsync(Local(files), MaxBytes, resolver, null, Ct);

    private static string Grid(string blocks) => $$"""{ "layout": { "kind": "grid", "blocks": [ {{blocks}} ] } }""";

    private static Task<HomePackValidation> TemplateAsync(string template, Dictionary<string, string>? more = null)
    {
        var files = new Dictionary<string, string>
        {
            ["designs/t.json"] = """{ "options": { "motto": "hi" }, "layout": { "kind": "template", "template": "designs/t.liquid" } }""",
            ["designs/t.liquid"] = template,
            ["assets/a.png"] = "png",
        };
        foreach (var (path, content) in more ?? [])
        {
            files[path] = content;
        }
        return ValidateAsync(files);
    }

    // ---- Grid ----

    [Fact]
    public async Task Overlapping_blocks_are_errors_and_auto_height_takes_one_row()
    {
        var overlap = await ValidateAsync(new() { ["designs/d.json"] = Grid("""
            { "id": "a", "type": "inbox", "x": 0, "y": 0, "w": 6, "h": 4 },
            { "id": "b", "type": "usage", "x": 4, "y": 2, "w": 6, "h": 2 }
            """) });
        overlap.Errors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("overlap"),
            e => e.Path.ShouldBe("designs/d.json#/layout/blocks/1"));

        var stacked = await ValidateAsync(new() { ["designs/d.json"] = Grid("""
            { "id": "a", "type": "room", "x": 0, "y": 0, "w": 12, "h": "auto" },
            { "id": "b", "type": "board", "x": 0, "y": 1, "w": 12, "h": "auto" }
            """) });
        stacked.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Unknown_block_types_are_errors()
    {
        var result = await ValidateAsync(new() { ["designs/d.json"] = Grid("""{ "id": "a", "type": "weather", "x": 0, "y": 0, "w": 4, "h": 2 }""") });
        var error = result.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("unknown_block");
        error.Path.ShouldBe("designs/d.json#/layout/blocks/0/type");
    }

    [Fact]
    public async Task Built_in_block_options_are_checked_against_their_schema()
    {
        var result = await ValidateAsync(new() { ["designs/d.json"] = Grid("""
            { "id": "a", "type": "agents", "x": 0, "y": 0, "w": 4, "h": 2, "options": { "view": "carousel" } },
            { "id": "b", "type": "agent", "x": 4, "y": 0, "w": 4, "h": 2 },
            { "id": "c", "type": "screen", "x": 8, "y": 0, "w": 4, "h": 2, "options": { "agent": "@ada", "mode": "live", "volume": 3 } },
            { "id": "d", "type": "agents", "x": 0, "y": 2, "w": 12, "h": 2, "options": { "agents": ["@ada", "0193f8a0-0000-7000-8000-000000000001"], "view": "row" } }
            """) });
        result.Errors.Select(e => e.Code).ShouldAllBe(c => c == "invalid_options");
        result.Errors.ShouldContain(e => e.Path == "designs/d.json#/layout/blocks/0/options/view");
        result.Errors.ShouldContain(e => e.Path.StartsWith("designs/d.json#/layout/blocks/1/options", StringComparison.Ordinal) && e.Message.Contains("agent", StringComparison.Ordinal));
        result.Errors.ShouldContain(e => e.Path.StartsWith("designs/d.json#/layout/blocks/2/options", StringComparison.Ordinal));
        result.Errors.ShouldNotContain(e => e.Path.Contains("/blocks/3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Script_block_options_and_minimum_size_follow_the_block_manifest()
    {
        var files = new Dictionary<string, string>
        {
            ["blocks/radar/block.json"] = """
                { "entry": "index.html", "minSize": { "w": 4 },
                  "options": { "type": "object", "properties": { "speed": { "type": "integer", "maximum": 10 } }, "additionalProperties": false } }
                """,
            ["blocks/radar/index.html"] = "<canvas></canvas>",
            ["designs/d.json"] = Grid("""
                { "id": "a", "type": "script:radar", "x": 0, "y": 0, "w": 4, "h": 2, "options": { "speed": 3 } },
                { "id": "b", "type": "script:radar", "x": 4, "y": 0, "w": 2, "h": 2, "options": { "speed": 30 } }
                """),
        };
        var result = await ValidateAsync(files);
        result.Errors.Select(e => (e.Code, e.Path)).OrderBy(e => e.Code, StringComparer.Ordinal).ShouldBe(
        [
            ("invalid_options", "designs/d.json#/layout/blocks/1/options/speed"),
            ("too_small", "designs/d.json#/layout/blocks/1"),
        ]);

        files["blocks/radar/block.json"] = """{ "entry": "index.html", "options": { "type": "object", "$ref": "https://example.com/remote.json" } }""";
        var broken = await ValidateAsync(files);
        broken.Errors.ShouldContain(e => e.Code == "invalid_schema" || e.Code == "invalid_options");
    }

    // ---- References ----

    [Fact]
    public async Task References_to_other_packs_resolve_against_installed_packs()
    {
        HomePackResolver resolver = (key, _) => Task.FromResult(key == "nor0x/synthwave"
            ? new HomePackItems(new HashSet<string> { "neon" }, new HashSet<string>(), new HashSet<string> { "radar" })
            : null);
        var files = new Dictionary<string, string>
        {
            ["designs/ok.json"] = """{ "theme": "nor0x/synthwave#neon", "layout": { "kind": "grid", "blocks": [ { "id": "r", "type": "script:nor0x/synthwave#radar", "x": 0, "y": 0, "w": 4, "h": 2 } ] } }""",
            ["designs/gone.json"] = """{ "theme": "nor0x/synthwave#missing", "layout": { "kind": "grid", "blocks": [] } }""",
            ["designs/other.json"] = """{ "theme": "someone/else#theme", "layout": { "kind": "grid", "blocks": [] } }""",
        };
        var result = await ValidateAsync(files, resolver);
        result.Errors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("item_not_found"),
            e => e.Path.ShouldBe("designs/gone.json#/theme"));
        result.Warnings.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            w => w.Code.ShouldBe("dependency_missing"),
            w => w.Path.ShouldBe("designs/other.json#/theme"));

        // A shared pack must list what it uses in its dependencies.
        var shared = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["pack.json"] = Encoding.UTF8.GetBytes("""
                { "schema": "otomo.pack/v1", "name": "wall", "title": "Wall", "version": "1.0.0", "author": { "id": "sam" }, "homeApi": 1,
                  "designs": [{ "name": "ok", "file": "designs/ok.json" }] }
                """),
            ["designs/ok.json"] = Encoding.UTF8.GetBytes(files["designs/ok.json"]),
        };
        var unlisted = await HomePackValidator.ValidateAsync(shared, MaxBytes, resolver, null, Ct);
        unlisted.Errors.ShouldBeEmpty();
        unlisted.Warnings.Select(w => w.Code).ShouldBe(["dependency_missing", "dependency_missing"]);
    }

    // ---- Templates ----

    private const string GoodTemplate = """
        <section class="crew">
          {% assign working = agents | where: "group", "working" %}
          <h1>{{ user.greeting }}, {{ user.name | upcase }} — {{ options.motto }}</h1>
          {% for agent in agents limit: 3 %}
            <article data-status="{{ agent.status }}" style="--hp: {{ agent.stats.tokensToday | divided_by: 1000 }}%">
              <otomo-block type="agent-avatar" agent="@{{ agent.slug }}" size="48"></otomo-block>
              <otomo-link to="agent.chat" agent="{{ agent.id }}">{{ agent.name }}</otomo-link>
              <small>{{ agent.status | status_label }} · {{ agent.activitySince | relative_time }} · {{ agent.stats.tokensToday | number_short }}</small>
            </article>
          {% endfor %}
          {% case inbox.count %}{% when 0 %}<p>All quiet</p>{% else %}<p>{{ inbox.count }} waiting</p>{% endcase %}
          {% capture cost %}{{ usage.today.cost | money: usage.today.currency }}{% endcapture %}<p>{{ cost }} · {{ "@ada" | agent | map: "name" }}</p>
          {% raw %}{{ not liquid }}{% endraw %}
          <img src="asset:assets/a.png" alt="">
          <svg viewBox="0 0 10 10"><circle cx="5" cy="5" r="4" fill="var(--primary)"/></svg>
          <a href="https://otomo.dev">otomo</a>
          <otomo-block type="composer"></otomo-block>
        </section>
        """;

    [Fact]
    public async Task A_good_template_renders_with_home_data_and_loses_nothing()
    {
        var result = await TemplateAsync(GoodTemplate);
        result.Errors.ShouldBeEmpty();
        result.Warnings.ShouldBeEmpty();
        result.Removed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("<p>a</p>\n{% include 'x' %}", "liquid_tag", 2, 1)]
    [InlineData("<p>a</p>\n{% render 'x' %}", "liquid_tag", 2, 1)]
    [InlineData("<p>\n  {{ user.name | shout }}</p>", "liquid_filter", 2, 3)]
    [InlineData("<p>\n{% if user %}open", "liquid_syntax", 2, null)]
    [InlineData("<p>{{ 1 | divided_by: 0 }}</p>", "liquid_render", null, null)]
    [InlineData("<p>ok</p>\n<{{ tag }}>x", "liquid_in_markup", 2, 1)]
    [InlineData("<p>ok</p>\n<div {{ attr }}=\"1\">x</div>", "liquid_in_markup", 2, 1)]
    [InlineData("<style>\n.a { color: {{ c }} }</style>", "liquid_in_markup", 1, 1)]
    [InlineData("<otomo-block type=\"weather\"></otomo-block>", "unknown_block", 1, 1)]
    [InlineData("<otomo-block></otomo-block>", "missing_attribute", 1, 1)]
    [InlineData("<otomo-link to=\"nowhere\">x</otomo-link>", "unknown_route", 1, 1)]
    [InlineData("<p>\n<otomo-block type=\"script:radar\"></otomo-block></p>", "item_not_found", 2, 1)]
    [InlineData("<img src=\"asset:assets/missing.png\">", "missing_file", 1, 1)]
    public async Task Template_errors_carry_their_line_and_column(string template, string code, int? line, int? column)
    {
        var result = await TemplateAsync(template);
        var error = result.Errors.ShouldHaveSingleItem($"{string.Join("; ", result.Errors.Select(e => $"{e.Code} {e.Message}"))}");
        error.Code.ShouldBe(code);
        error.Path.ShouldBe("designs/t.liquid");
        if (line is not null)
        {
            error.Line.ShouldBe(line);
        }
        if (column is not null)
        {
            error.Column.ShouldBe(column);
        }
    }

    [Fact]
    public async Task Unknown_block_options_in_templates_are_warnings()
    {
        var result = await TemplateAsync("<otomo-block type=\"agent\" agent=\"@ada\" avatar-size=\"3\" data-x=\"1\"></otomo-block>");
        result.Errors.ShouldBeEmpty();
        result.Warnings.ShouldHaveSingleItem().Code.ShouldBe("unknown_option");
    }

    /// <summary>Every element §8.2 removes, at line 2 and the column of its tag.</summary>
    [Theory]
    [InlineData("<script>alert(1)</script>", "script")]
    [InlineData("<style>p { color: red }</style>", "style")]
    [InlineData("<iframe src=\"https://x\"></iframe>", "iframe")]
    [InlineData("<object data=\"x\"></object>", "object")]
    [InlineData("<embed src=\"x\">", "embed")]
    [InlineData("<form><p>x</p></form>", "form")]
    [InlineData("<input value=\"x\">", "input")]
    [InlineData("<button>x</button>", "button")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0\">", "meta")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://x\">", "link")]
    [InlineData("<base href=\"https://x\">", "base")]
    [InlineData("<template><p>x</p></template>", "template")]
    [InlineData("<slot></slot>", "slot")]
    [InlineData("<textarea>x</textarea>", "textarea")]
    [InlineData("<video src=\"x\"></video>", "video")]
    [InlineData("<svg><foreignObject><p>x</p></foreignObject></svg>", "foreignobject")]
    [InlineData("<svg><script>alert(1)</script></svg>", "script")]
    public async Task Removed_elements_are_reported_with_their_line(string markup, string element)
    {
        var result = await TemplateAsync($"<div>\n{markup}</div>");
        result.Errors.ShouldBeEmpty();
        var removed = result.Removed.ShouldHaveSingleItem();
        removed.Code.ShouldBe("html_removed");
        removed.Message.ShouldContain($"<{element}>");
        removed.Path.ShouldBe("designs/t.liquid");
        removed.Line.ShouldBe(2);
        removed.Column.ShouldBe(markup.IndexOf($"<{element}", StringComparison.OrdinalIgnoreCase) + 1);
    }

    /// <summary>Every attribute and URL §8.2 removes.</summary>
    [Theory]
    [InlineData("<p onclick=\"alert(1)\">x</p>", "onclick")]
    [InlineData("<img src=\"asset:assets/a.png\" onerror=\"alert(1)\">", "onerror")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "href")]
    [InlineData("<a href=\"http://example.com\">x</a>", "href")]
    [InlineData("<a href=\"https://x\" target=\"_top\">x</a>", "target")]
    [InlineData("<img src=\"https://tracker.example/p.gif\">", "src")]
    [InlineData("<img src=\"data:image/png;base64,AAAA\">", "src")]
    [InlineData("<img srcset=\"asset:assets/a.png 1x, https://x/b.png 2x\">", "srcset")]
    [InlineData("<picture><source srcset=\"https://x/a.webp\"></picture>", "srcset")]
    [InlineData("<svg><use href=\"https://x/sprite.svg#a\"/></svg>", "href")]
    [InlineData("<svg><use xlink:href=\"https://x/sprite.svg#a\"/></svg>", "xlink:href")]
    [InlineData("<svg><a href=\"https://x\"><text>x</text></a></svg>", "<a>")]
    [InlineData("<svg><rect><animate attributeName=\"href\" to=\"javascript:alert(1)\"/></rect></svg>", "attributename")]
    [InlineData("<div style=\"background: url(https://tracker.example/p.gif)\">x</div>", "url(")]
    [InlineData("<div style=\"width: expression(alert(1))\">x</div>", "expression()")]
    [InlineData("<p formaction=\"x\">x</p>", "formaction")]
    public async Task Removed_attributes_are_reported_with_their_line(string markup, string what)
    {
        var result = await TemplateAsync($"<div>\n{markup}</div>");
        result.Errors.ShouldBeEmpty();
        var removed = result.Removed.ShouldHaveSingleItem();
        removed.Message.ShouldContain(what);
        removed.Line.ShouldBe(2);
    }

    // ---- CSS ----

    /// <summary>Every construct §8.1 removes, with its line and column.</summary>
    [Theory]
    [InlineData("@import url(\"https://x/a.css\");", "@import")]
    [InlineData("@import 'theme.css';", "@import")]
    [InlineData("@namespace svg url(http://www.w3.org/2000/svg);", "@namespace")]
    [InlineData("@charset \"utf-8\";", "@charset")]
    [InlineData("@font-face { font-family: x; src: url(https://x/f.woff2); }", "@font-face")]
    [InlineData("@page { margin: 0 }", "@page")]
    [InlineData("@property --x { syntax: '<length>'; inherits: false; initial-value: 0px; }", "@property")]
    [InlineData(".a { background: url(https://tracker.example/p.gif); }", "url(")]
    [InlineData(".a { background: url('https://tracker.example/p.gif'); }", "url()")]
    [InlineData(".a { background: url(//tracker.example/p.gif); }", "url(")]
    [InlineData(".a { background: url(data:image/png;base64,AAAA); }", "url(")]
    [InlineData(".a { width: expression(alert(1)); }", "expression()")]
    [InlineData(".a { -moz-binding: url(x.xml#b); }", "-moz-binding")]
    [InlineData(".a { behavior: url(x.htc); }", "behavior")]
    [InlineData(".a { background: image-set(\"https://x/a.png\" 1x); }", "image-set()")]
    [InlineData(".a { background: -webkit-image-set(\"https://x/a.png\" 1x); }", "-webkit-image-set()")]
    [InlineData(".a { background: \\75rl(https://x/a.png); }", "escape")]
    [InlineData(".a { background: element(#app); }", "element()")]
    [InlineData(".a { background: src(\"https://x\"); }", "src()")]
    [InlineData(":root ~ nav { display: none; }", "outside the surface")]
    [InlineData("body + * { opacity: 0; }", "outside the surface")]
    [InlineData("~ .rail { display: none; }", "outside the surface")]
    [InlineData("@scope (.a) { p { color: red } }", "@scope")]
    [InlineData("@media screen { @import url(https://x/a.css); }", "@import")]
    [InlineData(".a { beh/**/avior: url(x.htc); }", "not a declaration")]
    public async Task Removed_css_is_reported_with_its_line_and_column(string rule, string what)
    {
        var result = await TemplateAsync("<p>x</p>", new() { ["designs/t.css"] = $".ok {{ color: red; }}\n  {rule}" });
        result.Errors.ShouldBeEmpty();
        var removed = result.Removed.ShouldHaveSingleItem();
        removed.Code.ShouldBe("css_removed");
        removed.Path.ShouldBe("designs/t.css");
        removed.Message.ShouldContain(what);
        removed.Line.ShouldBe(2);
        removed.Column.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(3);

        var css = HomeCss.Sanitize($".ok {{ color: red; }}\n  {rule}", "t.css").Css;
        css.ShouldNotContain("https://", Case.Insensitive);
        css.ShouldNotContain("expression", Case.Insensitive);
        css.ShouldContain("[data-home-surface] .ok");
    }

    [Fact]
    public void Css_is_scoped_to_the_surface_and_keeps_modern_css_as_written()
    {
        var result = HomeCss.Sanitize("""
            :root { --glow: oklch(0.7 0.2 330); }
            html, body.dark .hud, .a > .b:hover, :is(.c, .d) { color: color-mix(in oklch, var(--glow), white 20%); }
            @media (prefers-reduced-motion: no-preference) {
              .hud { animation: pulse 2s ease-in-out infinite, glow 1s; }
            }
            @container (min-width: 400px) { .card { padding: clamp(1rem, 2vw, 2rem); } }
            @supports (backdrop-filter: blur(4px)) { .glass { backdrop-filter: blur(4px); } }
            @layer base { .x { margin: 0 } }
            .nest { color: red; &:hover { color: blue; } .child { color: green; } }
            @keyframes pulse { from { opacity: 1 } 50% { opacity: .5 } to { opacity: 1 } }
            .bg { background-image: url(asset:assets/grid.svg), url("asset:assets/sky.png"); }
            """, "x.css", path => $"/api/home/assets/{path.Replace('/', '_')}");
        result.Removed.ShouldBeEmpty();
        var css = result.Css;
        css.ShouldContain("[data-home-surface] {\n--glow: oklch(0.7 0.2 330);");
        css.ShouldContain("[data-home-surface], [data-home-surface].dark .hud, [data-home-surface] .a > .b:hover, [data-home-surface] :is(.c, .d) {");
        css.ShouldContain("color: color-mix(in oklch, var(--glow), white 20%);");
        css.ShouldContain("animation: home-pulse 2s ease-in-out infinite, home-glow 1s;");
        css.ShouldContain("@keyframes home-pulse {");
        css.ShouldContain("@media (prefers-reduced-motion: no-preference) {\n[data-home-surface] .hud {");
        css.ShouldContain("@container (min-width: 400px) {\n[data-home-surface] .card {\npadding: clamp(1rem, 2vw, 2rem);");
        css.ShouldContain("@layer base {\n[data-home-surface] .x {");
        css.ShouldContain("&:hover {\ncolor: blue;");
        css.ShouldContain("url(\"/api/home/assets/assets_grid.svg\")");
        css.ShouldContain("\"/api/home/assets/assets_sky.png\"");
    }

    [Fact]
    public async Task Style_attributes_with_bound_custom_properties_are_kept()
    {
        var result = await TemplateAsync("<div style=\"--hp: {{ agents[0].stats.tokensToday | divided_by: 1000 }}%; width: calc(var(--hp) * 1%)\">x</div>");
        result.Errors.ShouldBeEmpty();
        result.Removed.ShouldBeEmpty();
    }

    // ---- Tokens and contrast ----

    [Theory]
    [InlineData("url(https://tracker.example/p.gif)")]
    [InlineData("red; } body { display: none")]
    [InlineData("expression(alert(1))")]
    public async Task Token_values_must_be_plain_values(string value)
    {
        var result = await ValidateAsync(new() { ["themes/t.json"] = $$"""{ "scheme": "dark", "tokens": { "radius": "{{value.Replace("\"", "\\\"", StringComparison.Ordinal)}}" } }""" });
        var error = result.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("invalid_token");
        error.Path.ShouldBe("themes/t.json#/tokens/radius");
    }

    [Theory]
    [InlineData("radius", "12px", null)]
    [InlineData("radius", "0.5rem", null)]
    [InlineData("radius", "huge", "invalid_token")]
    [InlineData("font-body", "inter", null)]
    [InlineData("font-body", "Comic Sans", "invalid_token")]
    [InlineData("font-body", "asset:assets/a.png", "invalid_token")]
    [InlineData("primary", "asset:assets/a.png", "invalid_token")]
    [InlineData("sparkle", "#fff", "unknown_token")]
    public async Task Tokens_are_known_and_have_values_of_their_kind(string token, string value, string? code)
    {
        var result = await ValidateAsync(new()
        {
            ["themes/t.json"] = $$"""{ "scheme": "dark", "tokens": { "{{token}}": "{{value}}" } }""",
            ["assets/a.png"] = "png",
        });
        var issues = result.Errors.Concat(result.Warnings).Where(i => !i.Code.StartsWith("contrast", StringComparison.Ordinal)).ToList();
        if (code is null)
        {
            issues.ShouldBeEmpty();
        }
        else
        {
            issues.ShouldHaveSingleItem().ShouldSatisfyAllConditions(i => i.Code.ShouldBe(code), i => i.Path.ShouldBe($"themes/t.json#/tokens/{token}"));
        }
    }

    [Fact]
    public async Task Low_contrast_is_a_warning_and_an_error_for_app_wide_themes()
    {
        const string Tokens = """ "tokens": { "background": "#808080", "foreground": "rgb(140 140 140)", "surface": "white", "surface-foreground": "hsl(0 0% 10%)" } """;
        var plain = await ValidateAsync(new() { ["themes/grey.json"] = $$"""{ "scheme": "light", {{Tokens}} }""" });
        plain.Errors.ShouldBeEmpty();
        plain.Warnings.Select(w => (w.Code, w.Path)).ShouldBe(
        [
            ("contrast", "themes/grey.json#/tokens/foreground"),
            ("contrast", "themes/grey.json#/tokens/background"),
        ]);

        var wide = await ValidateAsync(new() { ["themes/grey.json"] = $$"""{ "scheme": "light", "appWide": true, {{Tokens}} }""" });
        wide.Errors.Count.ShouldBe(2);
        wide.Errors.ShouldAllBe(e => e.Code == "contrast");
    }

    [Fact]
    public async Task Contrast_is_checked_per_scheme_and_unknown_colors_are_reported()
    {
        var result = await ValidateAsync(new()
        {
            ["themes/both.json"] = """
                { "scheme": "both", "tokens": {
                    "light": { "background": "#ffffff", "foreground": "#111111" },
                    "dark": { "background": "#000000", "foreground": "#222222" },
                    "primary": "color-mix(in oklch, red, blue)" } }
                """,
        });
        result.Warnings.ShouldContain(w => w.Code == "contrast" && w.Path == "themes/both.json#/tokens/dark/foreground" && w.Message.Contains("dark", StringComparison.Ordinal));
        result.Warnings.ShouldNotContain(w => w.Path == "themes/both.json#/tokens/light/foreground");
        result.Warnings.ShouldContain(w => w.Code == "contrast_unchecked");
    }

    [Theory]
    [InlineData("#fff", "#000", 21)]
    [InlineData("white", "black", 21)]
    [InlineData("oklch(1 0 0)", "oklch(0 0 0)", 21)]
    [InlineData("rgb(255 255 255)", "rgba(0, 0, 0, 1)", 21)]
    [InlineData("hsl(0 0% 100%)", "#000000ff", 21)]
    [InlineData("#777", "#fff", 4.48)]
    [InlineData("oklch(0.49 0.2 265)", "oklch(0.99 0 0)", 6.4)]
    public void Contrast_ratios_match_wcag(string a, string b, double ratio)
    {
        HomeContrast.Ratio(HomeContrast.Parse(a)!.Value, HomeContrast.Parse(b)!.Value).ShouldBe(ratio, 0.35);
    }

    [Fact]
    public async Task The_sample_data_covers_every_scope()
    {
        foreach (var scope in HomeCatalog.Scopes)
        {
            HomeCatalog.SampleData.TryGetProperty(scope, out _).ShouldBeTrue(scope);
        }
        (await TemplateAsync("{% for a in agents %}{{ a.name }}{% endfor %}{{ threads.recent[0].title }}{{ jobs.upcoming[0].name }}")).Errors.ShouldBeEmpty();
    }
}
