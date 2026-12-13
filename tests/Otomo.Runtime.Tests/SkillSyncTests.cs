using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core.Entities;
using Otomo.Runtime.Skills;
using Otomo.Sandbox;
using Otomo.Sandbox.Fake;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SK-04: the hash manifest decides what is uploaded; detached skills are removed; only skill files go in.</summary>
public sealed class SkillSyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class MemorySkillContent : ISkillContent
    {
        public Dictionary<string, Dictionary<string, SkillFileContent>> Files { get; } = new(StringComparer.Ordinal);

        public int Reads { get; private set; }

        public Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(Skill skill, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<string, SkillFileContent>>(Files[skill.Name]);
        }
    }

    private static SkillFileContent Text(string text, bool executable = false) => new(Encoding.UTF8.GetBytes(text), executable);

    private static Skill Skill(string name, string hash) => new() { Id = Guid.CreateVersion7(), Name = name, Description = name, ContentHash = hash, Enabled = true };

    [Fact]
    public async Task Only_changed_skills_are_uploaded_and_detached_ones_removed()
    {
        var sandbox = new FakeSandboxSession(Guid.CreateVersion7());
        var content = new MemorySkillContent();
        content.Files["pdf"] = new() { ["SKILL.md"] = Text("pdf v1"), ["scripts/build.py"] = Text("print(1)", executable: true) };
        content.Files["notes"] = new() { ["SKILL.md"] = Text("notes"), ["references/a.md"] = Text("a") };
        var pdf = Skill("pdf", "h1");
        var notes = Skill("notes", "n1");

        var first = await SkillSync.SyncAsync(sandbox, content, [pdf, notes], Ct);
        first.Uploaded.ShouldBe(["notes", "pdf"]);
        sandbox.ArchiveUploads.Count.ShouldBe(2);
        sandbox.ArchiveUploads.ShouldAllBe(u => u.Path == SkillPaths.Root);
        sandbox.ReadText("~/.otomo/skills/pdf/SKILL.md").ShouldBe("pdf v1");
        (sandbox.ModeOf("~/.otomo/skills/pdf/scripts/build.py") & 0x49).ShouldBe(0x49);
        (sandbox.ModeOf("~/.otomo/skills/pdf/SKILL.md") & 0x49).ShouldBe(0);
        sandbox.ReadText("~/.otomo/skills/.manifest.json").ShouldBe("""{"notes":"n1","pdf":"h1"}""");

        // Nothing changed: one manifest read, no upload, no content read.
        var reads = content.Reads;
        var second = await SkillSync.SyncAsync(sandbox, content, [pdf, notes], Ct);
        (second.Uploaded.Count, second.Removed.Count).ShouldBe((0, 0));
        sandbox.ArchiveUploads.Count.ShouldBe(2);
        content.Reads.ShouldBe(reads);

        // pdf gets a new version without its script; notes is detached.
        content.Files["pdf"] = new() { ["SKILL.md"] = Text("pdf v2") };
        pdf.ContentHash = "h2";
        var third = await SkillSync.SyncAsync(sandbox, content, [pdf], Ct);
        third.Uploaded.ShouldBe(["pdf"]);
        third.Removed.ShouldBe(["notes"]);
        sandbox.ArchiveUploads.Count.ShouldBe(3);
        sandbox.ArchiveUploads.Last().Entries.ShouldAllBe(e => e.StartsWith("/home/agent/.otomo/skills/pdf", StringComparison.Ordinal));
        sandbox.ReadText("~/.otomo/skills/pdf/SKILL.md").ShouldBe("pdf v2");
        sandbox.FileExists("~/.otomo/skills/pdf/scripts/build.py").ShouldBeFalse();
        sandbox.FileExists("~/.otomo/skills/notes/SKILL.md").ShouldBeFalse();
        sandbox.ReadText("~/.otomo/skills/.manifest.json").ShouldBe("""{"pdf":"h2"}""");
    }

    [Fact]
    public async Task A_tampered_manifest_never_deletes_outside_the_skills_folder()
    {
        var sandbox = new FakeSandboxSession(Guid.CreateVersion7());
        await sandbox.WriteFileAsync("~/keep/important.txt", new MemoryStream("x"u8.ToArray()), null, Ct);
        await sandbox.WriteFileAsync(SkillPaths.Manifest, new MemoryStream("""{"../../keep":"x","..":"y","pdf":"old"}"""u8.ToArray()), null, Ct);
        var content = new MemorySkillContent();
        content.Files["pdf"] = new() { ["SKILL.md"] = Text("pdf") };

        var result = await SkillSync.SyncAsync(sandbox, content, [Skill("pdf", "new")], Ct);
        result.Removed.ShouldBeEmpty();
        result.Uploaded.ShouldBe(["pdf"]);
        sandbox.FileExists("~/keep/important.txt").ShouldBeTrue();

        // Garbage instead of JSON: everything is uploaded again.
        await sandbox.WriteFileAsync(SkillPaths.Manifest, new MemoryStream("not json"u8.ToArray()), null, Ct);
        (await SkillSync.SyncAsync(sandbox, content, [Skill("pdf", "new")], Ct)).Uploaded.ShouldBe(["pdf"]);
    }

    [Fact]
    public async Task Tools_sync_skills_before_they_use_the_sandbox()
    {
        var content = new MemorySkillContent();
        content.Files["pdf"] = new() { ["SKILL.md"] = Text("pdf") };
        var provider = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s =>
        {
            s.AddSingleton<ISkillContent>(content);
            s.AddSingleton<ISandboxManager>(provider);
            s.AddSingleton<IRuntimeEnvironment, SandboxToolTests.SandboxEnvironment>();
        });
        var skill = Skill("pdf", "h1");
        f.Store.Skills[skill.Id] = skill;
        var agent = f.CreateAgent(new Otomo.Core.Agents.AgentConfig
        {
            SkillIds = [skill.Id],
            Sandbox = new Otomo.Core.Agents.SandboxSettings { Enabled = true },
            Tools = new Otomo.Core.Agents.ToolSettings { EnabledBuiltins = ["list_files"] },
        });
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("list_files", new { path = "~/.otomo/skills" })), Turns.Text("done"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "go")).TaskId!.Value)).Status.ShouldBe(Otomo.Durable.DurableTaskStatus.Completed);
        var result = (await f.EntriesAsync(thread)).OfType(Otomo.Core.Entries.EntryTypes.ToolResult).Single().Payload<Otomo.Core.Entries.ToolResultPayload>();
        result.Status.ShouldBe(Otomo.Core.ToolResultStatus.Ok, result.Content.Single().Text);
        provider.For(agent.Id).ReadText("~/.otomo/skills/pdf/SKILL.md").ShouldBe("pdf");
    }
}
