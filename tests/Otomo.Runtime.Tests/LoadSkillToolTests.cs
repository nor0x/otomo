using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Skills;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SK-03: <c>load_skill</c> with and without a sandbox, one file, and unknown or detached skills.</summary>
public sealed class LoadSkillToolTests
{
    private sealed class MemorySkillContent : ISkillContent
    {
        public Dictionary<Guid, Dictionary<string, SkillFileContent>> Files { get; } = [];

        public Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(Skill skill, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, SkillFileContent>>(Files[skill.Id]);
    }

    private static SkillFileContent Text(string text, bool executable = false) => new(Encoding.UTF8.GetBytes(text), executable);

    private static async Task<(string Text, ToolResultStatus Status, IReadOnlyList<string> Tools)> CallAsync(bool sandbox, params object[] calls)
    {
        var content = new MemorySkillContent();
        await using var f = new RuntimeFixture(s => s.AddSingleton<ISkillContent>(content));
        var report = new Skill { Id = Guid.CreateVersion7(), Name = "pdf-report", Description = "Build PDF reports.", Enabled = true };
        var hidden = new Skill { Id = Guid.CreateVersion7(), Name = "hidden", Description = "Not attached.", Enabled = true };
        f.Store.Skills[report.Id] = report;
        f.Store.Skills[hidden.Id] = hidden;
        content.Files[report.Id] = new()
        {
            ["SKILL.md"] = Text("---\nname: pdf-report\ndescription: Build PDF reports.\n---\n# PDF report\nRun scripts/build.py.\n"),
            ["references/style.md"] = Text("Use sentence case.\n"),
            ["scripts/build.py"] = Text("print('pdf')\n", executable: true),
            ["assets/logo.png"] = new([0x89, 0x50, 0x4E, 0x47, 0, 1, 2], false),
        };
        content.Files[hidden.Id] = new() { ["SKILL.md"] = Text("secret") };

        var agent = f.CreateAgent(new AgentConfig { SkillIds = [report.Id], Sandbox = new SandboxSettings { Enabled = sandbox } });
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools([.. calls.Select(c => ("load_skill", c))]), Turns.Text("done"));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "make a report")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var results = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>()).ToList();
        var tools = f.Models.For(RuntimeFixture.Primary).Requests[0].Options!.Tools!.Select(t => t.Name).ToList();
        return (string.Join("\n=====\n", results.Select(r => r.Content.Single().Text)), results.Last().Status, tools);
    }

    [Fact]
    public async Task With_a_sandbox_it_returns_skill_md_and_sandbox_paths()
    {
        var (text, status, tools) = await CallAsync(sandbox: true, new { name = "pdf-report" });
        status.ShouldBe(ToolResultStatus.Ok);
        tools.ShouldContain("load_skill");
        text.ShouldContain("# Skill: pdf-report");
        text.ShouldContain("description: Build PDF reports.");
        text.ShouldContain("Run scripts/build.py.");
        text.ShouldContain("~/.otomo/skills/pdf-report/scripts/build.py (13 B, executable)");
        text.ShouldContain("~/.otomo/skills/pdf-report/references/style.md");
        text.ShouldNotContain("Use sentence case."); // files are read on demand
    }

    [Fact]
    public async Task Without_a_sandbox_scripts_cannot_run_and_references_are_inline()
    {
        var (text, _, _) = await CallAsync(sandbox: false, new { name = "pdf-report" });
        text.ShouldContain("You have no sandbox, so the skill's scripts cannot run.");
        text.ShouldContain("- references/style.md (19 B, included below)");
        text.ShouldContain("## references/style.md\n\nUse sentence case.");
        text.ShouldContain("- scripts/build.py (13 B)");
        text.ShouldNotContain("print('pdf')");
        text.ShouldNotContain("~/.otomo");
    }

    [Fact]
    public async Task One_file_unknown_files_binary_files_and_unattached_skills()
    {
        var (text, _, _) = await CallAsync(sandbox: true,
            new { name = "pdf-report", file = "references/style.md" },
            new { name = "pdf-report", file = "nope.md" },
            new { name = "pdf-report", file = "assets/logo.png" },
            new { name = "hidden" });
        // Read-only calls run in parallel, so results arrive in any order.
        var parts = text.Split("\n=====\n");
        parts.Length.ShouldBe(4);
        parts.ShouldContain("# pdf-report/references/style.md\n\nUse sentence case.\n");
        parts.ShouldContain(p => p.StartsWith("Error (skill_file_not_found)", StringComparison.Ordinal));
        parts.ShouldContain(p => p.StartsWith("Error (binary_file)", StringComparison.Ordinal));
        parts.ShouldContain("Error (skill_not_found): There is no skill named 'hidden'. Your skills: pdf-report.");
    }

    [Fact]
    public async Task Agents_without_skills_do_not_get_the_tool()
    {
        await using var f = new RuntimeFixture(s => s.AddSingleton<ISkillContent>(new MemorySkillContent()));
        var thread = await f.CreateThreadAsync(f.CreateAgent());
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("hi"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "hello")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        f.Models.For(RuntimeFixture.Primary).Requests[0].Options!.Tools!.Select(t => t.Name).ShouldNotContain("load_skill");
    }
}
