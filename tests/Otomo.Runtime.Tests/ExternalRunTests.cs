using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.ExternalHarness;
using Otomo.Runtime.Projections;
using Otomo.Sandbox;
using Otomo.Sandbox.Fake;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>
/// EH-04: <c>otomo.external-run</c> with the fake sandbox: the CLI process starts once, its output is mapped from the stored
/// offset, and a harness killed during <c>stream</c> continues on another process without a second CLI process or
/// duplicated entries.
/// </summary>
public sealed class ExternalRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static class Claude
    {
        public const string Init = """{"type":"system","subtype":"init","session_id":"sess-1","model":"claude-sonnet-4-6","tools":["Bash"]}""";
        public const string Hello = """{"type":"assistant","message":{"id":"msg_1","role":"assistant","content":[{"type":"text","text":"Hello"}]},"session_id":"sess-1"}""";
        public const string ToolUse = """{"type":"assistant","message":{"id":"msg_1","role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"ls"}}]},"session_id":"sess-1"}""";
        public const string ToolResult = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"a.txt","is_error":false}]},"session_id":"sess-1"}""";
        public const string Done = """{"type":"assistant","message":{"id":"msg_2","role":"assistant","content":[{"type":"text","text":"Done."}]},"session_id":"sess-1"}""";
        public const string Result = """{"type":"result","subtype":"success","is_error":false,"result":"Done.","session_id":"sess-1","total_cost_usd":0.0123,"usage":{"input_tokens":10,"output_tokens":5,"cache_creation_input_tokens":2,"cache_read_input_tokens":3}}""";

        public static string Lines(params string[] lines) => string.Join("", lines.Select(l => l + "\n"));
    }

    internal static void Configure(IServiceCollection services, FakeSandboxManager sandboxes)
    {
        services.AddSingleton<ISandboxManager>(sandboxes);
        services.AddOtomoExternalHarness();
    }

    /// <summary>An external agent with a sandbox whose CLI is installed and signed in.</summary>
    internal static Agent CreateAgent(RuntimeFixture f, FakeSandboxManager sandboxes, ExternalCliConfig? cli = null, bool acknowledged = true)
    {
        cli ??= new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode, PermissionMode = ExternalPermissionMode.AcceptEdits };
        var agent = f.CreateAgent(new AgentConfig
        {
            Instructions = "Be brief.",
            Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli, ExternalCli = cli },
            Sandbox = new SandboxSettings { Enabled = true },
        }, "Claude");
        agent.HarnessKind = HarnessKind.ExternalCli;
        agent.ExternalCliTermsAcknowledgedAt = acknowledged ? f.Clock.GetUtcNow() : null;
        var session = sandboxes.For(agent.Id);
        if (cli.Cli == ExternalCliKind.Codex)
        {
            session.OnExec("command -v codex", "codex-cli 0.177.4\n");
            session.AddFile("/home/agent/.codex/auth.json", "{}", "0600");
        }
        else
        {
            session.OnExec("command -v claude", "2.1.346 (Claude Code)\n");
            session.AddFile("/home/agent/.claude/.credentials.json", "{}", "0600");
        }
        return agent;
    }

    internal static async Task<string> ProcessAsync(FakeSandboxSession session, int count = 1)
    {
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(session.ProcessCalls.Count(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true) >= count),
            "the CLI process to start");
        var processes = await session.ListProcessesAsync(Ct);
        return processes.Where(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).Last().ProcessId;
    }

    internal static async Task<RunFinished> FinishedAsync(RuntimeFixture f, Guid runId, int timeoutMs = 15_000)
    {
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(f.Projected<RunFinished>().Any(r => r.RunId == runId)), $"run {runId} to finish",
            () => string.Join(", ", f.Projected<object>().Select(p => p.GetType().Name)), timeoutMs);
        return f.Projected<RunFinished>().Single(r => r.RunId == runId);
    }

    internal static async Task<List<EntryRecord>> EntriesAsync(RuntimeFixture f, Guid threadId) => [.. await f.EntriesAsync(threadId)];

    [Fact]
    public void Inline_ui_appends_the_interactive_ui_section_to_the_instructions()
    {
        var off = ExternalCliRunTaskDefinition.InstructionsFor(new AgentConfig { Instructions = "Be brief." });
        off.ShouldStartWith("Be brief.\n\n");
        off.ShouldNotContain("# Interactive UI");

        var on = ExternalCliRunTaskDefinition.InstructionsFor(new AgentConfig { Instructions = "Be brief.", Ui = new UiSettings { Inline = true } });
        on.ShouldStartWith(off.TrimEnd() + "\n\n# Interactive UI\n\n");
        on.ShouldEndWith(Context.PromptTexts.OpenUi);
    }

    [Fact]
    public void The_preamble_names_the_browser_tools_only_when_the_browser_is_on()
    {
        var off = ExternalCliRunTaskDefinition.InstructionsFor(new AgentConfig { Instructions = "Be brief." });
        off.ShouldEndWith(ExternalCliRunTaskDefinition.Preamble);
        off.ShouldNotContain("browser_");

        var on = ExternalCliRunTaskDefinition.InstructionsFor(new AgentConfig { Instructions = "Be brief.", Browser = new BrowserSettings { Mode = BrowserMode.Headless } });
        on.ShouldBe("Be brief.\n\n" + ExternalCliRunTaskDefinition.Preamble + "\n" + ExternalCliRunTaskDefinition.BrowserPreamble);
    }

    [Fact]
    public async Task A_run_starts_the_cli_once_and_maps_its_output_into_entries_tool_calls_and_usage()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "List the files", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);

        var spec = session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        spec.Command.ShouldContain("; exec claude -p --output-format stream-json --input-format stream-json --verbose");
        spec.Command.ShouldContain("--permission-mode acceptEdits");
        spec.Stdin.ShouldNotBeNull().ShouldContain("List the files");
        session.StdinWrites.ShouldContain(w => w.ProcessId == processId && w.Close);
        // The files the CLI reads exist before it starts.
        var runDir = spec.Command.Split(' ').First(w => w.EndsWith("/instructions.md", StringComparison.Ordinal));
        (await session.ReadFileAsync(runDir, 0, null, Ct)).Text().ShouldContain("Be brief.");

        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Hello, Claude.ToolUse, Claude.ToolResult, Claude.Done, Claude.Result));
        session.CompleteProcess(processId, 0);
        var run = await FinishedAsync(f, runId);

        run.Status.ShouldBe(RunStatus.Completed);
        var entries = await EntriesAsync(f, threadId);
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.ToolResult, EntryTypes.AssistantMessage]);
        entries.ShouldAllBe(e => e.State == EntryState.Sealed);
        var first = EntryJson.Read<AssistantMessagePayload>(entries[1].Payload)!;
        first.Text.ShouldBe("Hello");
        first.Model.ModelId.ShouldBe("claude-code:claude-sonnet-4-6");
        first.Model.ConnectionId.ShouldBe(Guid.Empty);
        first.ToolCalls.ShouldHaveSingleItem().Name.ShouldBe("cli.Bash");
        EntryJson.Read<ToolResultPayload>(entries[2].Payload)!.Content.ShouldHaveSingleItem().Text.ShouldBe("a.txt");
        EntryJson.Read<AssistantMessagePayload>(entries[3].Payload)!.Text.ShouldBe("Done.");

        var call = f.Projected<ToolCallCreated>().ShouldHaveSingleItem();
        call.ToolName.ShouldBe("cli.Bash");
        call.Source.ShouldBe(ToolSource.Builtin);
        call.ProviderCallId.ShouldBe("toolu_1");
        f.Projected<ToolCallChanged>().Last().Status.ShouldBe(ToolCallStatus.Succeeded);
        var step = f.Projected<RunStepStarted>().ShouldHaveSingleItem();
        step.AssistantEntrySeq.ShouldBe(entries[1].Seq);
        var usage = f.Projected<ExternalUsageRecorded>().ShouldHaveSingleItem();
        usage.ModelId.ShouldBe("claude-code:claude-sonnet-4-6");
        usage.InputTokens.ShouldBe(15);
        usage.OutputTokens.ShouldBe(5);
        usage.CachedInputTokens.ShouldBe(3);
        usage.CostMicroUsd.ShouldBe(12_300);
        f.Projected<ExternalSessionSaved>().ShouldHaveSingleItem().SessionId.ShouldBe("sess-1");
        f.Store.Threads[threadId].ExternalSessionId.ShouldBe("sess-1");
        var finished = f.Projected<RunFinished>().ShouldHaveSingleItem();
        finished.CostMicroUsd.ShouldBe(12_300);
        finished.StepCount.ShouldBe(1);
        session.ProcessCalls.Count(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).ShouldBe(1);
        // The run's folder is removed at the end.
        await Should.ThrowAsync<OtomoException>(() => session.StatAsync(runDir, Ct));
    }

    /// <summary>Crashes once, before the second commit of the <c>stream</c> phase that maps output.</summary>
    [Fact]
    public async Task A_thread_of_an_external_agent_without_any_model_is_named_after_its_first_message()
    {
        // Claude Code on a subscription, no provider connection: no small task, default or agent model writes titles (#59).
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes);
        // RuntimeFixture.CreateAgent gives every agent a model; an external agent on a subscription has none.
        var version = f.Store.Versions[agent.CurrentVersionId];
        version.Config = version.Config with { Model = version.Config.Model with { Primary = null } };
        f.Store.Workspace.Settings.SmallTaskModel.ShouldBeNull();
        f.Store.Workspace.Settings.DefaultModel.ShouldBeNull();
        var threadId = await f.CreateThreadAsync(agent, title: "");
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Refactor the invoice export so it streams rows instead of loading everything", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);
        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Done, Claude.Result));
        session.CompleteProcess(processId, 0);
        (await FinishedAsync(f, runId)).Status.ShouldBe(RunStatus.Completed);

        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ThreadTitleGenerated>().Any(), "the title");
        f.Store.Threads[threadId].Title.ShouldBe("Refactor the invoice export so it streams rows instead of…");
        f.Models.Calls.ShouldNotContain(c => c.Context.Purpose == ModelPurpose.Title);
    }

    private sealed class CrashInStream : IDurableFaultInjector
    {
        private int _streamCommits;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct)
        {
            var mapsOutput = batch.Ops.Any(o => o is UpdateTaskOp { Update.Phase: "stream" })
                && batch.Ops.Any(o => o is AppendEntryOp or UpdateStreamingEntryOp);
            return mapsOutput && Interlocked.Increment(ref _streamCommits) == 2 && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException("killed during stream")
                : default;
        }

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    [Fact]
    public async Task A_harness_killed_during_stream_continues_after_restart_without_a_second_process_or_duplicates()
    {
        var sandboxes = new FakeSandboxManager();
        var faults = new CrashInStream();
        await using var first = new RuntimeFixture(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<IDurableFaultInjector>(faults);
        });
        var agent = CreateAgent(first, sandboxes);
        var threadId = await first.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await first.StartAsync();
        await first.SubmitAsync(threadId, "List the files", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);

        // First commit: the open assistant entry ("Hello").
        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Hello));
        await RuntimeFixture.WaitUntilAsync(async () => (await first.EntriesAsync(threadId)).Any(e => e.Type == EntryTypes.AssistantMessage), "the first entry");
        // Second commit (the tool call joins the same message): the process dies before it lands.
        session.AppendProcessOutput(processId, Claude.Lines(Claude.ToolUse));
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(faults.Fired && !first.Harness.IsRunning), "the simulated crash");

        // The CLI keeps running in the sandbox meanwhile and finishes.
        session.AppendProcessOutput(processId, Claude.Lines(Claude.ToolResult, Claude.Done, Claude.Result));
        session.CompleteProcess(processId, 0);

        first.Clock.Advance(TimeSpan.FromMinutes(2));
        await using var second = first.Restart(s => Configure(s, sandboxes));
        await second.StartAsync();
        var run = await FinishedAsync(second, runId);

        run.Status.ShouldBe(RunStatus.Completed);
        session.ProcessCalls.Count(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).ShouldBe(1);
        var entries = await EntriesAsync(second, threadId);
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.ToolResult, EntryTypes.AssistantMessage],
            string.Join("\n", entries.Select(e => $"{e.Seq} {e.Type} {e.State} {e.Id} {e.Payload.ToJsonString()}")));
        entries.ShouldAllBe(e => e.State == EntryState.Sealed);
        var hello = EntryJson.Read<AssistantMessagePayload>(entries[1].Payload)!;
        hello.Text.ShouldBe("Hello");
        hello.ToolCalls.ShouldHaveSingleItem();
        second.Projected<ToolCallCreated>().Where(c => c.ProviderCallId == "toolu_1").ShouldHaveSingleItem();
        second.Projected<RunStepStarted>().ShouldHaveSingleItem();
        second.Projected<ExternalUsageRecorded>().ShouldHaveSingleItem();
        second.Projected<RunFinished>().ShouldHaveSingleItem();
        (await second.Storage.GetTaskAsync(runId, Ct))!.RestartCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, false, true, ExternalCliErrors.NotInstalled, ExternalCliActions.Install)]
    [InlineData(true, false, true, ExternalCliErrors.NotSignedIn, ExternalCliActions.SignIn)]
    [InlineData(true, true, false, ExternalCliErrors.TermsNotAcknowledged, ExternalCliActions.AcknowledgeTerms)]
    public async Task A_cli_that_is_not_ready_fails_the_run_with_an_action_hint(bool installed, bool signedIn, bool acknowledged, string code, string action)
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes, acknowledged: acknowledged);
        var session = sandboxes.For(agent.Id);
        if (!installed)
        {
            session.OnExec(r => r.Command.Contains("command -v claude", StringComparison.Ordinal) ? new Sandbox.Contracts.ExecResult(127, "", "", 1, false, false) : null);
        }
        if (!signedIn)
        {
            await session.DeleteFileAsync("/home/agent/.claude/.credentials.json", false, Ct);
        }
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Hi", runId: runId);
        var run = await FinishedAsync(f, runId);

        run.Status.ShouldBe(RunStatus.Failed);
        run.ErrorCode.ShouldBe(code);
        var error = EntryJson.Read<ErrorPayload>((await f.EntriesAsync(threadId)).Last(e => e.Type == EntryTypes.Error).Payload)!;
        error.Code.ShouldBe(code);
        error.Action.ShouldBe(action);
        session.ProcessCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_cli_that_exits_with_an_error_fails_the_run_with_its_stderr()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Hi", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);
        session.CompleteProcess(processId, 1, "not json at all\n", "Error: something broke\n");
        var run = await FinishedAsync(f, runId);

        run.Status.ShouldBe(RunStatus.Failed);
        run.ErrorCode.ShouldBe(ExternalCliErrors.CliFailed);
        var entries = await f.EntriesAsync(threadId);
        var unknown = entries.Single(e => e.Type == EntryTypes.ExternalEvent);
        EntryJson.Read<ExternalEventPayload>(unknown.Payload)!.Event.GetProperty("line").GetString().ShouldBe("not json at all");
        EntryJson.Read<ErrorPayload>(entries.Last(e => e.Type == EntryTypes.Error).Payload)!.Message.ShouldContain("Error: something broke");
    }

    [Fact]
    public async Task Cancelling_a_run_interrupts_the_cli_then_kills_it_and_seals_its_entries_as_aborted()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Work for a while", runId: runId);
        var session = sandboxes.For(agent.Id);
        session.IgnoreSigint = true;
        var processId = await ProcessAsync(session);
        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Hello, Claude.ToolUse));
        await RuntimeFixture.WaitUntilAsync(async () => (await f.EntriesAsync(threadId)).Any(e => e.Type == EntryTypes.AssistantMessage), "the first entry");
        await f.Harness.CancelTaskAsync(runId, "test", Ct);
        var run = await FinishedAsync(f, runId, timeoutMs: 30_000);

        run.Status.ShouldBe(RunStatus.Cancelled);
        session.Signals.Select(s => s.Signal).ShouldBe(["SIGINT", "SIGKILL"]);
        var assistant = (await f.EntriesAsync(threadId)).Single(e => e.Type == EntryTypes.AssistantMessage);
        assistant.State.ShouldBe(EntryState.Sealed);
        EntryJson.Read<AssistantMessagePayload>(assistant.Payload)!.State.ShouldBe(AssistantMessageState.Aborted);
        f.Projected<ToolCallChanged>().Last().Status.ShouldBe(ToolCallStatus.Cancelled);
    }

    [Fact]
    public async Task Messages_sent_during_a_run_queue_and_the_next_turn_resumes_the_vendor_session()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s => Configure(s, sandboxes));
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "First", runId: runId);
        var session = sandboxes.For(agent.Id);
        var first = await ProcessAsync(session);
        await f.SubmitAsync(threadId, "Second");
        session.AppendProcessOutput(first, Claude.Lines(Claude.Init, Claude.Done, Claude.Result));
        session.CompleteProcess(first, 0);

        var second = await ProcessAsync(session, count: 2);
        var spec = session.ProcessCalls.Last(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true);
        spec.Command.ShouldContain("--resume sess-1");
        spec.Stdin.ShouldNotBeNull().ShouldContain("Second");
        spec.Stdin.ShouldNotContain("First");
        session.AppendProcessOutput(second, Claude.Lines(Claude.Init, Claude.Done, Claude.Result));
        session.CompleteProcess(second, 0);
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(f.Projected<RunFinished>().Count() == 2), "both runs to finish");
        f.Projected<RunFinished>().ShouldAllBe(r => r.Status == RunStatus.Completed);
    }
    private sealed class MemorySkillContent : Skills.ISkillContent
    {
        public Task<IReadOnlyDictionary<string, Skills.SkillFileContent>> ReadFilesAsync(Skill skill, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, Skills.SkillFileContent>>(new Dictionary<string, Skills.SkillFileContent>
            {
                ["SKILL.md"] = new(System.Text.Encoding.UTF8.GetBytes($"---\nname: {skill.Name}\ndescription: {skill.Description}\n---\nDo it well.\n"), false),
            });
    }

    [Theory]
    [InlineData(ExternalCliKind.ClaudeCode)]
    [InlineData(ExternalCliKind.Codex)]
    public async Task Skills_instructions_and_the_mcp_config_are_in_the_sandbox_before_the_cli_starts(ExternalCliKind kind)
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = new RuntimeFixture(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<Skills.ISkillContent>(new MemorySkillContent());
        });
        var skill = new Skill { Id = Guid.CreateVersion7(), Name = "pdf-report", Description = "Build PDF reports.", Enabled = true };
        f.Store.Skills[skill.Id] = skill;
        var agent = CreateAgent(f, sandboxes, new ExternalCliConfig { Cli = kind });
        f.NewVersion(agent, f.Store.Versions[agent.CurrentVersionId].Config with { SkillIds = [skill.Id] });
        var session = sandboxes.For(agent.Id);
        session.AddFile(kind == ExternalCliKind.Codex ? "~/.agents/skills/mine/SKILL.md" : "~/.claude/skills/mine/SKILL.md", "the user's own skill");
        var runId = Guid.CreateVersion7();
        var runDir = ExternalCliAdapterBase.RunDirectory(runId);
        var seen = new List<string>();
        session.OnProcess(spec =>
        {
            if (spec.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true)
            {
                var root = kind == ExternalCliKind.Codex ? "~/.agents/skills" : "~/.claude/skills";
                var files = kind == ExternalCliKind.Codex
                    ? new[] { $"{root}/pdf-report/SKILL.md", "/home/agent/.codex/AGENTS.md" }
                    : [$"{root}/pdf-report/SKILL.md", $"{runDir}/instructions.md", $"{runDir}/mcp.json"];
                foreach (var file in files)
                {
                    try
                    {
                        session.StatAsync(file, CancellationToken.None).GetAwaiter().GetResult();
                        seen.Add(file);
                    }
                    catch (OtomoException)
                    {
                        // missing
                    }
                }
            }
            return null;
        });
        var threadId = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Report", runId: runId);
        var processId = await ProcessAsync(session);

        seen.Count.ShouldBe(kind == ExternalCliKind.Codex ? 2 : 3, string.Join(", ", seen));
        // The user's own skill in the CLI's folder stays.
        (await session.StatAsync(kind == ExternalCliKind.Codex ? "~/.agents/skills/mine/SKILL.md" : "~/.claude/skills/mine/SKILL.md", Ct)).ShouldNotBeNull();
        var instructions = kind == ExternalCliKind.Codex
            ? "/home/agent/.codex/AGENTS.md"
            : $"{runDir}/instructions.md";
        var text = (await session.ReadFileAsync(instructions, 0, null, Ct)).Text();
        text.ShouldContain("Be brief.");
        text.ShouldContain("publish_artifact");

        if (kind == ExternalCliKind.Codex)
        {
            var transcript = await File.ReadAllTextAsync(Path.Combine(RepoPaths.Root, "tests", "fixtures", "codex", "session.jsonl"), Ct);
            session.AppendProcessOutput(processId, transcript);
        }
        else
        {
            session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Done, Claude.Result));
        }
        session.CompleteProcess(processId, 0);
        var run = await FinishedAsync(f, runId);
        run.Status.ShouldBe(RunStatus.Completed);
        if (kind == ExternalCliKind.Codex)
        {
            var plan = await f.DocAsync<PlanDoc>(threadId, ThreadDocs.Plan);
            plan.ShouldNotBeNull().Items.Select(i => i.Status).ShouldBe([PlanItemStatus.Done, PlanItemStatus.Done]);
            var entries = await f.EntriesAsync(threadId);
            entries.Count(e => e.Type == EntryTypes.ToolResult).ShouldBe(4); // command, file change, MCP call, web search
            entries.Count(e => e.Type == EntryTypes.ExternalEvent).ShouldBe(3);
            f.Projected<ToolCallCreated>().Select(c => c.ToolName).ShouldBe(["cli.command_execution", "cli.file_change", "cli.mcp_tool_call", "cli.web_search"]);
            f.Projected<ExternalUsageRecorded>().ShouldHaveSingleItem().ModelId.ShouldBe("codex:default");
            EntryJson.Read<NoticePayload>(entries.First(e => e.Type == EntryTypes.Notice).Payload)!.Code.ShouldBe("external_cli_no_approvals");
        }
    }

    [Fact]
    public async Task Attachments_are_copied_into_the_workspace_and_named_in_the_prompt()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new SandboxToolTests.MemoryFiles();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        var image = files.Add("screenshot.png", "image/png", png);
        var gone = files.Add("gone.txt", "bye");
        files.Files.Remove(gone.FileId);
        await using var f = new RuntimeFixture(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<Core.Abstractions.IFileService>(files);
        });
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.Harness.SubmitAsync(threadId, new SubmissionRequest(Guid.NewGuid().ToString("N"), SubmissionTypes.UserMessage,
            new ThreadSubmission { Text = "What is in this picture?", Attachments = [image, gone], RunId = runId }.ToJson()), Ct);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);

        (await session.ReadFileAsync("/home/agent/workspace/uploads/screenshot.png", 0, null, Ct)).Data.ShouldBe(png);
        var stdin = session.ProcessCalls.Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).Stdin.ShouldNotBeNull();
        stdin.ShouldContain("What is in this picture?");
        stdin.ShouldContain("/home/agent/workspace/uploads/screenshot.png (image/png, 7 bytes)");
        stdin.ShouldContain("/home/agent/workspace/uploads/gone.txt");
        ExternalCliRunTaskDefinition.AttachmentPath(image).ShouldBe("/home/agent/workspace/uploads/screenshot.png");

        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Done, Claude.Result));
        session.CompleteProcess(processId, 0);
        (await FinishedAsync(f, runId)).Status.ShouldBe(RunStatus.Completed);
        // Only the file that no longer exists gets a notice.
        var notice = EntryJson.Read<NoticePayload>((await EntriesAsync(f, threadId)).Single(e => e.Type == EntryTypes.Notice).Payload)!;
        notice.Code.ShouldBe("external_cli_attachments");
        notice.Text.ShouldContain("gone.txt");
        notice.Text.ShouldNotContain("screenshot.png");
    }

    // ---------- images of tool results (issue 33) ----------

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private const string KeptPath = "/home/agent/.claude/projects/-home-agent-workspace/sess-1/tool-results/blob.png";

    /// <summary>A tool call and its result with the given content blocks (JSON).</summary>
    private static string[] ImageCall(string id, params string[] blocks) =>
    [
        $$$"""{"type":"assistant","message":{"id":"msg_{{{id}}}","role":"assistant","content":[{"type":"tool_use","id":"{{{id}}}","name":"mcp__otomo__browser_screenshot","input":{}}]}}""",
        $$$"""{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":[{{{string.Join(",", blocks)}}}]}]}}""",
    ];

    private static string TextBlock(string text) => $$"""{"type":"text","text":"{{text}}"}""";

    private static string ImageBlock(byte[] data) => $$$"""{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{Convert.ToBase64String(data)}}}"}}""";

    [Fact]
    public async Task Images_of_tool_results_are_stored_as_files_and_others_stay_placeholders()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new BrowserToolTests.MemoryFiles();
        await using var f = new RuntimeFixture(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<Core.Abstractions.IFileService>(files);
        });
        var agent = CreateAgent(f, sandboxes);
        var threadId = await f.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await f.StartAsync();
        await f.SubmitAsync(threadId, "Take a screenshot", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);
        byte[] kept = [.. Png, 4];
        using (var content = new MemoryStream(kept))
        {
            await session.WriteFileAsync(KeptPath, content, null, Ct);
        }
        using (var content = new MemoryStream(Png))
        {
            await session.WriteFileAsync("/home/agent/private/secret.png", content, null, Ct);
        }
        session.AddSymlink("/home/agent/workspace/link.png", "/home/agent/private/secret.png");
        session.AddSymlink("/home/agent/workspace/linked", "/home/agent/private");
        // The fake does not follow links: put the file where reading through the link finds it.
        using (var content = new MemoryStream(Png))
        {
            await session.WriteFileAsync("/home/agent/workspace/linked/secret.png", content, null, Ct);
        }

        session.AppendProcessOutput(processId, Claude.Lines(
        [
            Claude.Init,
            .. ImageCall("t1", TextBlock("Saved."), ImageBlock(Png), TextBlock($"[Image: source: {KeptPath}]"), TextBlock("Done.")),
            .. ImageCall("t2", TextBlock($"[Image: source: {KeptPath}]")),
            .. ImageCall("t3", TextBlock("[Image: source: /home/agent/private/secret.png]")),
            .. ImageCall("t4", TextBlock($"[Image: source: {KeptPath}.gone]")),
            .. ImageCall("t6", TextBlock("[Image: source: /home/agent/workspace/link.png]")),
            .. ImageCall("t7", TextBlock("[Image: source: /home/agent/workspace/linked/secret.png]")),
            .. ImageCall("t5", ImageBlock("<svg onload='x'/>"u8.ToArray())),
            Claude.Result,
        ]));
        session.CompleteProcess(processId, 0);
        (await FinishedAsync(f, runId)).Status.ShouldBe(RunStatus.Completed);

        var results = (await EntriesAsync(f, threadId)).Where(e => e.Type == EntryTypes.ToolResult)
            .Select(e => EntryJson.Read<ToolResultPayload>(e.Payload)!.Content).ToList();
        // The block and the line that names its file are one image, in its place in the result.
        results[0].Select(c => c.Type).ShouldBe(["text", "image", "text"]);
        results[0][0].Text.ShouldBe("Saved.");
        results[0][2].Text.ShouldBe("Done.");
        var image = results[0][1].File.ShouldNotBeNull();
        image.MimeType.ShouldBe("image/png");
        files.Files[image.FileId].Bytes.ShouldBe(Png);
        files.Files[image.FileId].File.Origin.ShouldBe(FileOrigin.ToolOutput);
        // Only a path: read from the sandbox.
        files.Files[results[1].ShouldHaveSingleItem().File.ShouldNotBeNull().FileId].Bytes.ShouldBe(kept);
        // Another path, a file that is gone, and bytes that are no image keep the text.
        results[2].ShouldHaveSingleItem().Text.ShouldBe("[Image: source: /home/agent/private/secret.png]");
        results[3].ShouldHaveSingleItem().Text.ShouldBe($"[Image: source: {KeptPath}.gone]");
        // A link in the workspace, as the file or a folder on the way, does not lead out of it.
        results[4].ShouldHaveSingleItem().Text.ShouldBe("[Image: source: /home/agent/workspace/link.png]");
        results[5].ShouldHaveSingleItem().Text.ShouldBe("[Image: source: /home/agent/workspace/linked/secret.png]");
        results[6].ShouldHaveSingleItem().Text.ShouldBe("[image]");
        files.Files.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_harness_killed_after_storing_an_image_does_not_store_it_again()
    {
        var sandboxes = new FakeSandboxManager();
        var files = new BrowserToolTests.MemoryFiles();
        var faults = new CrashInStream();
        await using var first = new RuntimeFixture(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<Core.Abstractions.IFileService>(files);
            s.AddSingleton<IDurableFaultInjector>(faults);
        });
        var agent = CreateAgent(first, sandboxes);
        var threadId = await first.CreateThreadAsync(agent);
        var runId = Guid.CreateVersion7();
        await first.StartAsync();
        await first.SubmitAsync(threadId, "Take a screenshot", runId: runId);
        var session = sandboxes.For(agent.Id);
        var processId = await ProcessAsync(session);

        session.AppendProcessOutput(processId, Claude.Lines(Claude.Init, Claude.Hello));
        await RuntimeFixture.WaitUntilAsync(async () => (await first.EntriesAsync(threadId)).Any(e => e.Type == EntryTypes.AssistantMessage), "the first entry");
        // The image is stored, then the commit with its result does not land.
        session.AppendProcessOutput(processId, Claude.Lines(ImageCall("t1", ImageBlock(Png))));
        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(faults.Fired && !first.Harness.IsRunning), "the simulated crash");
        files.Files.Count.ShouldBe(1);
        session.AppendProcessOutput(processId, Claude.Lines(Claude.Result));
        session.CompleteProcess(processId, 0);

        first.Clock.Advance(TimeSpan.FromMinutes(2));
        await using var second = first.Restart(s =>
        {
            Configure(s, sandboxes);
            s.AddSingleton<Core.Abstractions.IFileService>(files);
        });
        await second.StartAsync();
        (await FinishedAsync(second, runId)).Status.ShouldBe(RunStatus.Completed);

        var result = (await EntriesAsync(second, threadId)).Single(e => e.Type == EntryTypes.ToolResult);
        var stored = EntryJson.Read<ToolResultPayload>(result.Payload)!.Content.ShouldHaveSingleItem().File.ShouldNotBeNull();
        files.Files.Keys.ShouldBe([stored.FileId]);
    }
}

internal static class FileContentExtensions
{
    public static string Text(this Sandbox.FileContent file) => System.Text.Encoding.UTF8.GetString(file.Data);
}
