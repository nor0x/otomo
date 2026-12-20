using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Persistence;
using Otomo.Persistence.Startup;

namespace Otomo.Server.Outputs;

/// <summary>A built-in output type as seeded (spec 14 §4.1). <see cref="SkillName"/> is a built-in skill (spec 12).</summary>
public sealed record BuiltInOutputType(string Key, string Name, OutputKind Kind, string Description, string Contract, OutputValidation Validation, string? SkillName = null)
{
    public Guid Id => WellKnownIds.BuiltInOutputTypes[Key];
}

/// <summary>The built-in output types (spec 14 §4.1): seeded, read-only, copied by users to customize them.</summary>
public static class BuiltInOutputTypes
{
    private static readonly OutputValidation Message = new() { Delivery = OutputDelivery.Message, AutoPublishMessage = true };

    public static IReadOnlyList<BuiltInOutputType> All { get; } =
    [
        new("markdown", "Markdown document", OutputKind.Markdown,
            "A document written as the final answer, in markdown.",
            "Your final answer is the document, in GitHub-flavored markdown. Write only the document: no preamble before it and no remarks after it.",
            Message),
        new("json", "Structured JSON", OutputKind.Json,
            "Structured data as one JSON block at the end of the final answer. Copy it to add a JSON schema.",
            "End your final answer with exactly one ```json block that holds the result as valid JSON.",
            Message),
        new("chart", "Chart", OutputKind.Chart,
            "A chart as a Vega-Lite spec in the final answer.",
            "Produce a Vega-Lite v6 spec (\"$schema\": \"https://vega.github.io/schema/vega-lite/v6.json\") in one ```vega-lite block of your final answer; inline the data values.",
            Message with { ValidateJsonSchema = true }),
        new("html", "HTML page", OutputKind.Html,
            "A single self-contained web page.",
            "Write a single self-contained `index.html` (CSS and JavaScript inline, no external requests) and publish it.",
            new OutputValidation { AllowedMimeTypes = ["text/html"] }),
        new("code", "Code project", OutputKind.Code,
            "A project folder built in the sandbox. Copy it to add a starter template.",
            "Build the project in `workspace/<name>`; publish the folder; include a README.",
            new OutputValidation()),
        new("pdf", "PDF report", OutputKind.Pdf,
            "A PDF made with the pdf skill.",
            "Use the pdf skill; publish the PDF.",
            new OutputValidation { AllowedMimeTypes = ["application/pdf"] }, "pdf"),
        new("docx", "Word document", OutputKind.Docx,
            "A Word document made with the docx skill.",
            "Use the docx skill; publish the .docx.",
            new OutputValidation { AllowedMimeTypes = [OutputKinds.MimeTypeOf(OutputKind.Docx)!] }, "docx"),
        new("xlsx", "Excel workbook", OutputKind.Xlsx,
            "An Excel workbook made with the xlsx skill.",
            "Use the xlsx skill; publish the .xlsx.",
            new OutputValidation { AllowedMimeTypes = [OutputKinds.MimeTypeOf(OutputKind.Xlsx)!] }, "xlsx"),
        new("pptx", "PowerPoint deck", OutputKind.Pptx,
            "A PowerPoint deck made with the pptx skill.",
            "Use the pptx skill; publish the .pptx.",
            new OutputValidation { AllowedMimeTypes = [OutputKinds.MimeTypeOf(OutputKind.Pptx)!] }, "pptx"),
        new("openui", "Interactive UI", OutputKind.OpenUi,
            "An interactive view (cards, tables, charts, forms) drawn by otomo, saved as an artifact.",
            "Your final answer contains exactly one `openui` block: the deliverable. Use markdown around it only for short context.",
            Message),
    ];

    public static bool IsBuiltInId(Guid id) => All.Any(b => b.Id == id);
}

/// <summary>
/// Seeds the built-in output types into the default workspace and updates them in place on every start (after the
/// built-in skills, which they point at). A user output type that already has a built-in's name keeps it; that built-in
/// is then skipped.
/// </summary>
public sealed partial class BuiltInOutputTypeSeed(ILogger<BuiltInOutputTypeSeed> logger) : ISeedContributor
{
    public int Order => 30;

    public async Task SeedAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var existing = await db.OutputTypes.IgnoreQueryFilters().Where(o => o.WorkspaceId == WellKnownIds.DefaultWorkspace).ToListAsync(ct);
        var skillIds = await db.Skills.IgnoreQueryFilters()
            .Where(s => s.WorkspaceId == WellKnownIds.DefaultWorkspace && s.Source == SkillSource.BuiltIn).Select(s => s.Id).ToListAsync(ct);
        foreach (var builtIn in BuiltInOutputTypes.All)
        {
            var type = existing.FirstOrDefault(o => o.Id == builtIn.Id);
            if (type is null)
            {
                if (existing.Any(o => o.Name == builtIn.Name))
                {
                    LogNameTaken(builtIn.Name);
                    continue;
                }
                type = new OutputType { Id = builtIn.Id, WorkspaceId = WellKnownIds.DefaultWorkspace };
                db.OutputTypes.Add(type);
            }
            Guid? skillId = builtIn.SkillName is { } skill && WellKnownIds.BuiltInSkills.TryGetValue(skill, out var id) && skillIds.Contains(id) ? id : null;
            // EF only marks properties whose value changed, so unchanged built-ins are not saved again.
            type.Name = builtIn.Name;
            type.Kind = builtIn.Kind;
            type.Description = builtIn.Description;
            type.Contract = builtIn.Contract;
            type.JsonSchema = null;
            type.TemplateFileId = null;
            type.SkillId = skillId;
            type.IsBuiltIn = true;
            if (!SameValidation(type.Validation, builtIn.Validation))
            {
                type.Validation = builtIn.Validation;
            }
        }
    }

    internal static bool SameValidation(OutputValidation a, OutputValidation b) =>
        a.Delivery == b.Delivery && a.AutoPublishMessage == b.AutoPublishMessage && a.ValidateJsonSchema == b.ValidateJsonSchema
        && a.MaxRetries == b.MaxRetries && a.AllowedMimeTypes.SequenceEqual(b.AllowedMimeTypes, StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An output type named '{Name}' already exists; the built-in output type of that name is not installed")]
    private partial void LogNameTaken(string name);
}
