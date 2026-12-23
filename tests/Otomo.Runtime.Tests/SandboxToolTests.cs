using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-12: <c>shell</c>, <c>read_file</c>, <c>write_file</c>, <c>edit_file</c>, <c>list_files</c>, <c>search_files</c> with the fake sandbox.</summary>
public sealed class SandboxToolTests
{
    internal sealed class SandboxEnvironment : IRuntimeEnvironment
    {
        public bool SandboxAvailable => true;
    }

    internal sealed class MemoryFiles : IFileService
    {
        public Dictionary<Guid, (FileObject File, byte[] Bytes)> Files { get; } = [];

        public FileRef Add(string name, string text) => Add(name, "text/plain", Encoding.UTF8.GetBytes(text));

        public FileRef Add(string name, string mimeType, byte[] bytes)
        {
            var file = new FileObject { FileName = name, MimeType = mimeType, SizeBytes = bytes.Length };
            Files[file.Id] = (file, bytes);
            return new FileRef(file.Id, name, file.MimeType, bytes.Length);
        }

        public async Task<FileObject> CreateAsync(Stream content, string fileName, string mimeType, FileOrigin origin, CancellationToken ct)
        {
            using var bytes = new MemoryStream();
            await content.CopyToAsync(bytes, ct);
            return Files[Add(fileName, mimeType, bytes.ToArray()).FileId].File;
        }

        public Task<FileObject> GetAsync(Guid fileId, CancellationToken ct) => Task.FromResult(Files[fileId].File);

        public Task<(FileObject File, Stream Content)> OpenAsync(Guid fileId, CancellationToken ct) => Files.TryGetValue(fileId, out var f)
            ? Task.FromResult<(FileObject, Stream)>((f.File, new MemoryStream(f.Bytes)))
            : throw OtomoException.NotFound("file_not_found", $"File {fileId} does not exist.");
    }

    private static RuntimeFixture Fixture(FakeSandboxManager sandboxes, IFileService? files = null) => new(services =>
    {
        services.AddSingleton<IRuntimeEnvironment, SandboxEnvironment>();
        services.AddSingleton<ISandboxManager>(sandboxes);
        if (files is not null)
        {
            services.AddSingleton(files);
        }
    });

    private static AgentConfig SandboxConfig(int maxToolResultChars = 30_000) => new()
    {
        Sandbox = new SandboxSettings { Enabled = true },
        Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet, .. BuiltinToolNames.SandboxSet] },
        Context = new ContextSettings { MaxToolResultChars = maxToolResultChars },
    };

    /// <summary>Runs one turn of tool calls and returns the tool results in call order.</summary>
    private static async Task<List<ToolContent>> RunToolsAsync(RuntimeFixture f, Agent agent, params (string Name, object Args)[] calls)
    {
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(calls), Turns.Text("done"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "go")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        // Read-only tools run in parallel, so results are ordered by their calls.
        var order = entries.OfType(EntryTypes.AssistantMessage).SelectMany(e => e.Payload<AssistantMessagePayload>().ToolCalls).Select(c => c.ToolCallId).ToList();
        return [.. entries.OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>())
            .OrderBy(r => order.IndexOf(r.ToolCallId)).Select(r => r.Content.Single())];
    }

    private static JsonElement Json(ToolContent content)
    {
        content.Type.ShouldBe("json", customMessage: content.Text);
        return content.Json!.Value;
    }

    [Fact]
    public void Descriptors_follow_the_catalog()
    {
        var tools = new IAgentTool[] { new ShellTool(), new ReadFileTool(), new WriteFileTool(), new EditFileTool(), new ListFilesTool(), new SearchFilesTool() }
            .ToDictionary(t => t.Descriptor.Name, t => t.Descriptor);
        tools.Keys.ShouldBe(BuiltinToolNames.SandboxSet, ignoreOrder: true);
        tools.Values.ShouldAllBe(d => d.Needs == ToolNeeds.Sandbox && d.Source == ToolSource.Builtin);
        (tools["shell"].Risk, tools["shell"].Replay).ShouldBe((ToolRisk.Write, ToolReplay.Interrupted));
        (tools["read_file"].Risk, tools["read_file"].Replay).ShouldBe((ToolRisk.ReadOnly, ToolReplay.Safe));
        (tools["write_file"].Risk, tools["write_file"].Replay).ShouldBe((ToolRisk.Write, ToolReplay.Safe));
        (tools["edit_file"].Risk, tools["edit_file"].Replay).ShouldBe((ToolRisk.Write, ToolReplay.Interrupted));
        (tools["list_files"].Risk, tools["list_files"].Replay).ShouldBe((ToolRisk.ReadOnly, ToolReplay.Safe));
        (tools["search_files"].Risk, tools["search_files"].Replay).ShouldBe((ToolRisk.ReadOnly, ToolReplay.Safe));
        tools["shell"].ApprovalKey!(JsonElement.Parse("""{"command":"rm -rf /tmp/x"}""")).ShouldBe("rm -rf /tmp/x");
        tools["shell"].Timeout!.Value.ShouldBeGreaterThan(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Sandbox_tools_are_declared_only_with_an_enabled_sandbox()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var withSandbox = f.CreateAgent(SandboxConfig(), "Builder");
        var without = f.CreateAgent(SandboxConfig() with { Sandbox = new SandboxSettings { Enabled = false } }, "Writer");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("one"), Turns.Text("two"));
        await f.StartAsync();
        foreach (var agent in new[] { withSandbox, without })
        {
            var thread = await f.CreateThreadAsync(agent);
            (await f.WaitForEndAsync((await f.SubmitAsync(thread, "hi")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        }

        var requests = f.Models.For(RuntimeFixture.Primary).Requests;
        BuiltinToolNames.SandboxSet.ShouldAllBe(n => requests[0].Options!.Tools!.Any(t => t.Name == n));
        requests[1].Options!.Tools!.Select(t => t.Name).ShouldNotContain("shell");
    }

    [Fact]
    public async Task Shell_runs_commands_and_starts_background_processes()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var agent = f.CreateAgent(SandboxConfig());
        sandboxes.For(agent.Id).AddDirectory("src");
        sandboxes.For(agent.Id).OnExec("ls -la", "a.txt\nb.txt\n").OnExec("make", "", 2, "make: *** No rule\n");

        var results = await RunToolsAsync(f, agent,
            ("shell", new { command = "ls -la", cwd = "src", timeoutSeconds = 30 }),
            ("shell", new { command = "make" }),
            ("shell", new { command = "npm run dev", background = true }));

        var ls = Json(results[0]);
        ls.GetProperty("exitCode").GetInt32().ShouldBe(0);
        ls.GetProperty("stdout").GetString().ShouldBe("a.txt\nb.txt\n");
        ls.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        var make = Json(results[1]);
        make.GetProperty("exitCode").GetInt32().ShouldBe(2);
        make.GetProperty("stderr").GetString().ShouldBe("make: *** No rule\n");

        var background = Json(results[2]);
        var processId = background.GetProperty("processId").GetString()!;
        background.GetProperty("stdoutPath").GetString().ShouldBe($"~/.otomo/proc/{processId}/stdout");

        var calls = sandboxes.For(agent.Id).ExecCalls.ToList();
        calls.Select(c => (c.Command, c.Cwd, c.TimeoutSeconds)).ShouldBe([("ls -la", "src", 30), ("make", null, SandboxdApi.DefaultExecTimeoutSeconds)]);
        sandboxes.For(agent.Id).ProcessCalls.Single().ShouldSatisfyAllConditions(p => p.Command.ShouldBe("npm run dev"), p => p.Shell.ShouldBeTrue());
        sandboxes.SessionRequests.ShouldAllBe(id => id == agent.Id);
        sandboxes.Touches.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Shell_output_keeps_the_end_of_long_output()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var agent = f.CreateAgent(SandboxConfig(maxToolResultChars: 1000));
        sandboxes.For(agent.Id).OnExec("build", new string('x', 3000) + "ERROR at the end\n");

        var result = Json((await RunToolsAsync(f, agent, ("shell", new { command = "build" }))).Single());
        var stdout = result.GetProperty("stdout").GetString()!;
        stdout.ShouldStartWith("[truncated: 2017 earlier characters]\n");
        stdout.ShouldEndWith("ERROR at the end\n");
        result.GetProperty("truncated").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task File_tools_write_read_edit_list_and_search()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var agent = f.CreateAgent(SandboxConfig());
        var sandbox = sandboxes.For(agent.Id);
        sandbox.AddFile("notes/old.md", "TODO: one\n");

        var results = await RunToolsAsync(f, agent,
            ("write_file", new { path = "src/app.py", content = "print('hi')\nprint('hi')\n# TODO later\n" }),
            ("read_file", new { path = "src/app.py", offset = 2, limit = 1 }),
            ("edit_file", new { path = "src/app.py", oldText = "print('hi')", newText = "print('bye')" }),
            ("edit_file", new { path = "src/app.py", oldText = "print('hi')", newText = "print('bye')", replaceAll = true }),
            ("list_files", new { depth = 2 }),
            ("search_files", new { pattern = "TODO" }),
            ("read_file", new { path = "missing.txt" }));

        results.Select(r => r.Text).ShouldBe([
            "Wrote 37 bytes to src/app.py.",
            "print('hi')\n[lines 2–2 of 4]",
            "Error (ambiguous): oldText occurs 2 times; make it unique or set replaceAll.",
            "Replaced 2 occurrences in src/app.py.",
            ".: 4 entries\nnotes/\nsrc/\nnotes/old.md  10\nsrc/app.py  39",
            "notes/old.md:1: TODO: one\nsrc/app.py:3: # TODO later",
            "Error (file_not_found): '/home/agent/workspace/missing.txt' does not exist.",
        ]);
        sandbox.ReadText("src/app.py").ShouldBe("print('bye')\nprint('bye')\n# TODO later\n");
    }

    [Fact]
    public async Task Read_file_truncates_long_files_with_a_hint()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var agent = f.CreateAgent(SandboxConfig(maxToolResultChars: 1000));
        sandboxes.For(agent.Id).AddFile("big.txt", new string('a', 2500));
        sandboxes.For(agent.Id).AddFile("bin.dat", [1, 0, 2]);

        var results = await RunToolsAsync(f, agent, ("read_file", new { path = "big.txt" }), ("read_file", new { path = "bin.dat" }));
        results[0].Text!.ShouldBe(new string('a', 1000) + "\n[truncated: 1500 more characters; use offset/limit]");
        results[1].Text!.ShouldStartWith("Error (binary_file):");
    }

    [Fact]
    public async Task Unavailable_sandbox_is_an_error_result()
    {
        var sandboxes = new FakeSandboxManager { Failure = new OtomoException("sandbox_unavailable", "The container engine is not running.", 503) };
        await using var f = Fixture(sandboxes);
        var agent = f.CreateAgent(SandboxConfig());
        var result = (await RunToolsAsync(f, agent, ("list_files", new { }))).Single();
        result.Text.ShouldBe("Error (sandbox_unavailable): The container engine is not running.");
    }

    [Fact]
    public async Task Attachments_are_copied_to_uploads_before_the_first_sandbox_call()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new MemoryFiles();
        var attachment = files.Add("../../report.csv", "a,b\n1,2\n");
        await using var f = Fixture(sandboxes, files);
        var agent = f.CreateAgent(SandboxConfig());
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("read_file", new { path = "uploads/report.csv" })), Turns.Text("done"));
        await f.StartAsync();
        var submitted = await f.Harness.SubmitAsync(thread, new SubmissionRequest(Guid.NewGuid().ToString("N"), SubmissionTypes.UserMessage,
            new ThreadSubmission { Text = "summarize", Attachments = [attachment], RunId = Guid.CreateVersion7() }.ToJson()), RuntimeFixture.Ct);
        (await f.WaitForEndAsync(submitted.TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);

        SandboxUploads.PathFor(attachment).ShouldBe("uploads/report.csv");
        (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>().Content.Single().Text.ShouldBe("a,b\n1,2\n");
        f.Models.For(RuntimeFixture.Primary).Requests[0].Texts().ShouldContain("is in the sandbox at uploads/report.csv]");
        sandboxes.For(agent.Id).ReadText("uploads/report.csv").ShouldBe("a,b\n1,2\n");
    }
}
