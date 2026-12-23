using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Messages;
using Otomo.Sandbox;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>Workspace images in assistant messages (spec 06 §9.1): what counts as one, what is copied, and what is never read.</summary>
public sealed class MessageImageTests
{
    private const string Workspace = "/home/agent/workspace/";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    [Theory]
    [InlineData("![chart](chart.png)", "chart.png", "chart.png")]
    [InlineData("See ![](./out/chart.png \"Sales\") here", "./out/chart.png", "out/chart.png")]
    [InlineData("![a [b] c](/home/agent/workspace/chart.png)", "/home/agent/workspace/chart.png", "chart.png")]
    [InlineData("![a](file:///home/agent/workspace/chart.png)", "file:///home/agent/workspace/chart.png", "chart.png")]
    [InlineData("![a](<my chart.png>)", "my chart.png", "my chart.png")]
    [InlineData("![a](my%20chart.png)", "my%20chart.png", "my chart.png")]
    [InlineData("![a](chart(1).png)", "chart(1).png", "chart(1).png")]
    [InlineData("![a](chart\\(1.png)", "chart(1.png", "chart(1.png")]
    [InlineData("[![a](chart.png)](https://example.com)", "chart.png", "chart.png")]
    public void Finds_workspace_images_in_markdown(string text, string source, string path) =>
        MessageImages.References(text).ShouldBe([(source, Workspace + path)]);

    [Theory]
    [InlineData("no image, only [a link](chart.png)")]
    [InlineData("`![a](chart.png)`")]
    [InlineData("```md\n![a](chart.png)\n```")]
    [InlineData("~~~~\n```\n![a](chart.png)\n~~~~")]
    [InlineData("```\n![a](chart.png)")]
    [InlineData("![a](https://example.com/chart.png)")]
    [InlineData("![a](//example.com/chart.png)")]
    [InlineData("![a](data:image/png;base64,AAAA)")]
    [InlineData("![a](/api/files/0190a000-0000-7000-8000-000000000001)")]
    [InlineData("![a](/etc/passwd)")]
    [InlineData("![a](/home/agent/.claude/.credentials.json)")]
    [InlineData("![a](~/.ssh/id_rsa)")]
    [InlineData("![a](../.claude/.credentials.json)")]
    [InlineData("![a](/home/agent/workspace/../.claude/.credentials.json)")]
    [InlineData("![a](x/%2e%2e/%2E%2E/.claude/.credentials.json)")]
    [InlineData("![a](file:///home/agent/workspace/%2e%2e/.codex/auth.json)")]
    [InlineData("![a](file://server/home/agent/workspace/chart.png)")]
    public void Ignores_code_urls_and_paths_outside_the_workspace(string text) => MessageImages.References(text).ShouldBeEmpty();

    [Fact]
    public void Looks_for_each_image_once_and_for_a_limited_number()
    {
        MessageImages.References("![a](a.png) ![b](a.png) ![c](b.png)").Select(r => r.Source).ShouldBe(["a.png", "b.png"]);
        MessageImages.References(string.Concat(Enumerable.Range(0, 50).Select(i => $"![x]({i}.png)\n"))).Count.ShouldBe(MessageImages.MaxPerMessage);
    }

    [Fact]
    public void Recognizes_images_by_their_bytes()
    {
        MessageImages.TypeOf(Png).ShouldBe("image/png");
        MessageImages.TypeOf([0xFF, 0xD8, 0xFF, 0xE0]).ShouldBe("image/jpeg");
        MessageImages.TypeOf("GIF87a"u8).ShouldBe("image/gif");
        MessageImages.TypeOf("GIF89a"u8).ShouldBe("image/gif");
        MessageImages.TypeOf("RIFF\0\0\0\0WEBPVP8 "u8).ShouldBe("image/webp");
        MessageImages.TypeOf("RIFF\0\0\0\0WAVEfmt "u8).ShouldBeNull();
        MessageImages.TypeOf("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8).ShouldBeNull();
        MessageImages.TypeOf([]).ShouldBeNull();
    }

    [Fact]
    public async Task A_native_answer_carries_copies_of_the_workspace_images_it_shows()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new SandboxToolTests.MemoryFiles();
        await using var f = Fixture(sandboxes, files);
        var agent = f.CreateAgent(new AgentConfig { Sandbox = new SandboxSettings { Enabled = true } });
        var session = sandboxes.For(agent.Id);
        session.AddFile(Workspace + "out/chart.jpg", Png); // the bytes decide, not the name
        session.AddFile(Workspace + "notes.png", "not an image");
        session.AddFile(Workspace + "empty.png", []);
        session.AddFile(Workspace + "big.png", [.. Png, .. new byte[MessageImages.MaxBytes]]);
        session.AddFile("/home/agent/secret.png", Png);
        session.AddSymlink(Workspace + "link.png", "/home/agent/secret.png");
        session.AddSymlink(Workspace + "linked", "/home/agent");

        const string text = "![chart](out/chart.jpg) ![m](missing.png) ![n](notes.png) ![e](empty.png) ![b](big.png) ![l](link.png) ![d](linked/secret.png) "
            + "![s](/home/agent/secret.png) ![r](https://example.com/x.png)";
        var message = await AnswerAsync(f, agent, text);

        message.Text.ShouldBe(text);
        var image = message.Images.ShouldHaveSingleItem();
        image.Source.ShouldBe("out/chart.jpg");
        image.File.FileName.ShouldBe("chart.jpg");
        image.File.MimeType.ShouldBe("image/png");
        files.Files.ShouldHaveSingleItem().Value.Bytes.ShouldBe(Png);
        files.Files.ShouldContainKey(image.File.FileId);
        session.FileReads.ShouldBe([Workspace + "out/chart.jpg", Workspace + "notes.png"], ignoreOrder: true);
    }

    [Fact]
    public async Task An_answer_is_complete_without_its_images_when_the_sandbox_is_not_available_or_off()
    {
        var sandboxes = new FakeSandboxManager { Failure = new OtomoException("sandbox_unavailable", "The container engine is not running.", 503) };
        await using var f = Fixture(sandboxes, new SandboxToolTests.MemoryFiles());
        var message = await AnswerAsync(f, f.CreateAgent(new AgentConfig { Sandbox = new SandboxSettings { Enabled = true } }), "![a](a.png)");
        message.State.ShouldBe(AssistantMessageState.Complete);
        message.Images.ShouldBeEmpty();

        var running = new FakeSandboxManager();
        await using var g = Fixture(running, new SandboxToolTests.MemoryFiles());
        var agent = g.CreateAgent(new AgentConfig { Sandbox = new SandboxSettings { Enabled = false } });
        running.For(agent.Id).AddFile(Workspace + "a.png", Png);
        (await AnswerAsync(g, agent, "![a](a.png)")).Images.ShouldBeEmpty();
        running.For(agent.Id).FileReads.ShouldBeEmpty();
    }

    /// <summary>Kills the process after the first image was copied (and memoized), before the commit that seals its message.</summary>
    private sealed class CrashAfterCopy(SandboxToolTests.MemoryFiles files) : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) =>
            files.Files.Count > 0 && batch.Ops.Any(o => o is AppendEntryOp or UpdateStreamingEntryOp) && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException("killed after the copy")
                : default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    [Fact]
    public async Task Messages_of_an_external_cli_carry_their_images_once_also_after_a_crash()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new SandboxToolTests.MemoryFiles();
        var faults = new CrashAfterCopy(files);
        void Services(IServiceCollection s)
        {
            ExternalRunTests.Configure(s, sandboxes);
            s.AddSingleton<IFileService>(files);
        }
        await using var first = new RuntimeFixture(s =>
        {
            Services(s);
            s.AddSingleton<IDurableFaultInjector>(faults);
        });
        var agent = ExternalRunTests.CreateAgent(first, sandboxes);
        var session = sandboxes.For(agent.Id);
        session.AddFile(Workspace + "a.png", Png);
        session.AddFile(Workspace + "b.png", Png);
        var threadId = await first.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await first.StartAsync();
        await first.SubmitAsync(threadId, "Draw", runId: runId);
        var processId = await ExternalRunTests.ProcessAsync(session);

        // msg_1 is sealed by its tool call's result (stream), msg_2 by the end of the run (finish).
        session.AppendProcessOutput(processId, ExternalRunTests.Claude.Lines(
            ExternalRunTests.Claude.Init,
            ExternalRunTests.Claude.Hello.Replace("Hello", "First ![a](a.png)", StringComparison.Ordinal),
            ExternalRunTests.Claude.ToolUse,
            ExternalRunTests.Claude.ToolResult,
            ExternalRunTests.Claude.Done.Replace("Done.", "Then ![b](/home/agent/workspace/b.png) and ![gone](gone.png)", StringComparison.Ordinal),
            ExternalRunTests.Claude.Result));
        session.CompleteProcess(processId, 0);
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(faults.Fired && !first.Harness.IsRunning), "the simulated crash");

        first.Clock.Advance(TimeSpan.FromMinutes(2));
        await using var second = first.Restart(Services);
        await second.StartAsync();
        (await ExternalRunTests.FinishedAsync(second, runId)).Status.ShouldBe(RunStatus.Completed);

        var messages = (await second.EntriesAsync(threadId)).Where(e => e.Type == EntryTypes.AssistantMessage)
            .Select(e => EntryJson.Read<AssistantMessagePayload>(e.Payload)!).ToList();
        messages.Count.ShouldBe(2);
        messages[0].Images.ShouldHaveSingleItem().Source.ShouldBe("a.png");
        messages[1].Images.ShouldHaveSingleItem().Source.ShouldBe("/home/agent/workspace/b.png");
        files.Files.Count.ShouldBe(2); // the rerun used the stored copy of a.png
    }

    [Fact]
    public void Stored_messages_without_images_still_read() =>
        EntryJson.Read<AssistantMessagePayload>(System.Text.Json.Nodes.JsonNode.Parse(
            """{"text":"Hi","reasoning":null,"toolCalls":[],"state":"Complete","model":{"connectionId":"01900000-0000-7000-8000-000000000001","modelId":"m"},"stepId":"01900000-0000-7000-8000-000000000002"}"""))!
            .Images.ShouldBeEmpty();

    private static RuntimeFixture Fixture(FakeSandboxManager sandboxes, IFileService files) => new(services =>
    {
        services.AddSingleton<ISandboxManager>(sandboxes);
        services.AddSingleton(files);
    });

    private static async Task<AssistantMessagePayload> AnswerAsync(RuntimeFixture f, Agent agent, string text)
    {
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text(text));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "go")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        return (await f.EntriesAsync(thread)).OfType(EntryTypes.AssistantMessage).ShouldHaveSingleItem().Payload<AssistantMessagePayload>();
    }
}
