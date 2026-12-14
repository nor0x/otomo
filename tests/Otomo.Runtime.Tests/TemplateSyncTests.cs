using System.Text;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Runtime.Outputs;
using Otomo.Runtime.Skills;
using Otomo.Sandbox.Fake;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>OT-06: the output type's template is kept in <c>~/.otomo/templates/&lt;slug&gt;/</c> like skills.</summary>
public sealed class TemplateSyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class MemoryTemplates : IOutputTemplateContent
    {
        public Dictionary<Guid, (string Hash, Dictionary<string, SkillFileContent> Files)> Templates { get; } = [];

        public int Reads { get; private set; }

        public Task<string?> HashAsync(OutputType type, CancellationToken ct) =>
            Task.FromResult(Templates.TryGetValue(type.Id, out var t) ? t.Hash : null);

        public Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(OutputType type, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<string, SkillFileContent>>(Templates[type.Id].Files);
        }
    }

    private static SkillFileContent Text(string text) => new(Encoding.UTF8.GetBytes(text), false);

    private static OutputType Type(string name) => new() { Id = Guid.CreateVersion7(), Name = name, Kind = OutputKind.Code, TemplateFileId = Guid.CreateVersion7() };

    [Fact]
    public async Task The_template_is_uploaded_replaced_when_it_changes_and_removed_when_the_type_changes()
    {
        var sandbox = new FakeSandboxSession(Guid.CreateVersion7());
        var templates = new MemoryTemplates();
        var starter = Type("Svelte starter");
        templates.Templates[starter.Id] = ("h1", new() { ["package.json"] = Text("{}"), ["src/App.svelte"] = Text("<h1>hi</h1>") });

        (await TemplateSync.SyncAsync(sandbox, templates, starter, Ct)).Uploaded.ShouldBe(["svelte-starter"]);
        sandbox.ReadText("~/.otomo/templates/svelte-starter/src/App.svelte").ShouldBe("<h1>hi</h1>");
        sandbox.ReadText(OutputTemplates.Manifest).ShouldBe("""{"svelte-starter":"h1"}""");
        sandbox.ArchiveUploads.ShouldHaveSingleItem().Entries.ShouldAllBe(e => e.StartsWith("/home/agent/.otomo/templates/svelte-starter", StringComparison.Ordinal));

        // Unchanged: no upload and no content read.
        (await TemplateSync.SyncAsync(sandbox, templates, starter, Ct)).Uploaded.ShouldBeEmpty();
        templates.Reads.ShouldBe(1);

        // A new template replaces the folder as a whole.
        templates.Templates[starter.Id] = ("h2", new() { ["package.json"] = Text("{ \"v\": 2 }") });
        (await TemplateSync.SyncAsync(sandbox, templates, starter, Ct)).Uploaded.ShouldBe(["svelte-starter"]);
        sandbox.FileExists("~/.otomo/templates/svelte-starter/src/App.svelte").ShouldBeFalse();
        sandbox.ReadText("~/.otomo/templates/svelte-starter/package.json").ShouldBe("{ \"v\": 2 }");

        // Another output type: the old folder goes.
        var deck = Type("Company deck");
        templates.Templates[deck.Id] = ("d1", new() { ["master.pptx"] = Text("pptx") });
        var switched = await TemplateSync.SyncAsync(sandbox, templates, deck, Ct);
        switched.Uploaded.ShouldBe(["company-deck"]);
        switched.Removed.ShouldBe(["svelte-starter"]);
        sandbox.FileExists("~/.otomo/templates/svelte-starter/package.json").ShouldBeFalse();

        // No output type (or one without a template): nothing stays.
        (await TemplateSync.SyncAsync(sandbox, templates, null, Ct)).Removed.ShouldBe(["company-deck"]);
        sandbox.ReadText(OutputTemplates.Manifest).ShouldBe("{}");
        (await TemplateSync.SyncAsync(sandbox, templates, null, Ct)).Removed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_tampered_manifest_never_deletes_outside_the_templates_folder()
    {
        var sandbox = new FakeSandboxSession(Guid.CreateVersion7());
        await sandbox.WriteFileAsync("~/keep/important.txt", new MemoryStream("x"u8.ToArray()), null, Ct);
        await sandbox.WriteFileAsync(OutputTemplates.Manifest, new MemoryStream("""{"../../keep":"x","..":"y","old":"o"}"""u8.ToArray()), null, Ct);
        await sandbox.WriteFileAsync("~/.otomo/templates/old/a.txt", new MemoryStream("a"u8.ToArray()), null, Ct);

        (await TemplateSync.SyncAsync(sandbox, new MemoryTemplates(), null, Ct)).Removed.ShouldBe(["old"]);
        sandbox.ReadText("~/keep/important.txt").ShouldBe("x");
        sandbox.FileExists("~/.otomo/templates/old/a.txt").ShouldBeFalse();
    }
}
