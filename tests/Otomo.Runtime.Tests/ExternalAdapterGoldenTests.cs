using System.Globalization;
using System.Text;
using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.ExternalHarness;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>
/// EH-05, EH-06: the adapters' parsing and mapping of the hand-written transcripts in <c>tests/fixtures/claude-code</c> and
/// <c>tests/fixtures/codex</c>, compared with golden files; and the start commands and files of each CLI.
/// Set <c>OTOMO_UPDATE_GOLDEN=1</c> to rewrite the golden files after an intended change, then review the diff.
/// </summary>
public sealed class ExternalAdapterGoldenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid RunId = Guid.Parse("01900000-0000-7000-8000-0000000000e1");

    /// <summary>When the recorder says limit reports were seen.</summary>
    private static readonly DateTimeOffset Observed = new(2026, 12, 20, 21, 0, 0, TimeSpan.Zero);

    /// <summary>Writes every mapping call as one line.</summary>
    private sealed class Recorder : ExternalMappingContext
    {
        public StringBuilder Output { get; } = new();

        private void Line(string text) => Output.Append(text).Append('\n');

        private static string Q(string? value) => JsonSerializer.Serialize(value);

        public override void SessionStarted(string sessionId, string? model) => Line($"session {Q(sessionId)} model={Q(model)}");

        public override void Text(string messageId, string text) => Line($"text [{messageId}] {Q(text)}");

        public override void Reasoning(string messageId, string text) => Line($"reasoning [{messageId}] {Q(text)}");

        public override void ToolCall(string messageId, string callId, string name, JsonElement arguments) =>
            Line($"tool-call [{messageId}] {callId} cli.{name} {arguments.GetRawText()}");

        public override void ToolResult(string callId, bool isError, IReadOnlyList<CliToolContent> content)
        {
            Line($"tool-result {callId} {(isError ? "error" : "ok")} {Q(string.Join('\n', content.Select(c => c.Text)))}");
            foreach (var image in content.Select(c => c.Image).OfType<CliImage>())
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"  image bytes={image.Data?.Length ?? 0} path={Q(image.Path)}"));
            }
        }

        public override void Plan(IReadOnlyList<CliPlanItem> items) => Line("plan " + string.Join(" | ", items.Select(i => $"{i.Status}: {i.Text}")));

        public override void Error(string code, string message) => Line($"error {code} {Q(message)}");

        public override void Usage(long inputTokens, long outputTokens, long cachedInputTokens, decimal? costUsd) =>
            Line(string.Create(CultureInfo.InvariantCulture, $"usage in={inputTokens} out={outputTokens} cached={cachedInputTokens} cost={costUsd?.ToString(CultureInfo.InvariantCulture) ?? "none"}"));

        public override void Completed(bool success, string? errorMessage) => Line($"completed {(success ? "success" : "failure")} {Q(errorMessage)}");

        public override void Unmapped(string source, JsonElement evt) => Line($"external.event {source} {evt.GetRawText()}");

        public override DateTimeOffset Now => Observed;

        public override void Limit(IReadOnlyList<LimitWindow> windows)
        {
            foreach (var w in windows)
            {
                Line(string.Create(CultureInfo.InvariantCulture,
                    $"limit {w.Key} {Q(w.Label)} {w.DurationMinutes}m used={w.UsedPercent?.ToString(CultureInfo.InvariantCulture) ?? "none"} resets={w.ResetsAt?.ToString("O", CultureInfo.InvariantCulture) ?? "none"} {w.State}"));
            }
        }
    }

    private static async Task<string> MapAsync(IExternalCliAdapter adapter, string folder, string name)
    {
        var path = Path.Combine(RepoPaths.Root, "tests", "fixtures", folder, name + ".jsonl");
        await using var stream = File.OpenRead(path);
        var recorder = new Recorder();
        await foreach (var evt in adapter.ParseAsync(stream, Ct))
        {
            adapter.Map(evt, recorder);
        }
        return recorder.Output.ToString();
    }

    private static async Task VerifyAsync(string folder, string name, string actual)
    {
        var path = Path.Combine(RepoPaths.Root, "tests", "fixtures", folder, name + ".golden.txt");
        if (Environment.GetEnvironmentVariable("OTOMO_UPDATE_GOLDEN") == "1")
        {
            await File.WriteAllTextAsync(path, actual, Ct);
        }
        File.Exists(path).ShouldBeTrue($"Golden file {path} is missing; run with OTOMO_UPDATE_GOLDEN=1 to create it.");
        var expected = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n");
        actual.ShouldBe(expected, $"Mapping differs from {path}; run with OTOMO_UPDATE_GOLDEN=1 to update it.");
    }

    [Theory]
    [InlineData("session")]
    [InlineData("error")]
    [InlineData("limits")]
    [InlineData("limit-reached")]
    [InlineData("images")]
    public async Task Claude_code_transcripts_map_as_recorded(string name) =>
        await VerifyAsync("claude-code", name, await MapAsync(new ClaudeCodeAdapter(), "claude-code", name));

    [Theory]
    [InlineData("session")]
    [InlineData("error")]
    [InlineData("limit-reached")]
    [InlineData("images")]
    public async Task Codex_transcripts_map_as_recorded(string name) =>
        await VerifyAsync("codex", name, await MapAsync(new CodexAdapter(), "codex", name));

    [Fact]
    public async Task Lines_split_across_reads_and_a_missing_final_newline_still_parse()
    {
        var adapter = new ClaudeCodeAdapter();
        var bytes = Encoding.UTF8.GetBytes("""{"type":"system","subtype":"init","session_id":"s-ü"}""" + "\n" + """{"type":"result","subtype":"success","session_id":"s-ü"}""");
        var events = new List<CliEvent>();
        await foreach (var evt in adapter.ParseAsync(new TrickleStream(bytes), Ct))
        {
            events.Add(evt);
        }
        events.Select(e => e.Type).ShouldBe(["system", "result"]);
        events[0].String("session_id").ShouldBe("s-ü");
    }

    /// <summary>Returns one byte per read, splitting lines and UTF-8 sequences.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private static ExternalRunContext Context(ExternalCliConfig config, string? session = null, string? apiKey = null) => new()
    {
        RunId = RunId,
        AgentId = Guid.Parse("01900000-0000-7000-8000-0000000000e2"),
        Config = config,
        Prompt = "Summarize 'notes.md'",
        Instructions = "Be brief.",
        SessionId = session,
        RunDirectory = ExternalCliAdapterBase.RunDirectory(RunId),
        ApiKey = apiKey,
    };

    [Fact]
    public void Claude_code_starts_in_print_mode_with_stream_json_and_routes_permission_prompts_to_otomo()
    {
        var adapter = new ClaudeCodeAdapter();
        var config = new ExternalCliConfig { Cli = ExternalCliKind.ClaudeCode, Model = "claude-sonnet-4-6", ExtraArgs = ["--max-turns", "20"] };
        var spec = adapter.BuildStart(Context(config, session: "5d1c7a52"));
        var dir = ExternalCliAdapterBase.RunDirectory(RunId);
        spec.Command.ShouldBe("export PATH=\"$PATH:/otomo/accounts/claude-code/cli/bin\"; exec claude -p --output-format stream-json --input-format stream-json --verbose --resume 5d1c7a52 --model claude-sonnet-4-6 "
            + $"--append-system-prompt-file {dir}/instructions.md --mcp-config {dir}/mcp.json "
            + "--permission-mode default --permission-prompt-tool mcp__otomo__permission_prompt --allowedTools mcp__otomo --max-turns 20");
        spec.Shell.ShouldBeTrue();
        spec.Cwd.ShouldBe("/home/agent/workspace");
        spec.Name.ShouldBe(ExternalProcessNames.Run(RunId));
        var input = JsonElement.Parse(spec.Stdin!);
        input.GetProperty("type").GetString().ShouldBe("user");
        input.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString().ShouldBe("Summarize 'notes.md'");
        spec.Stdin!.ShouldEndWith("\n");
        spec.Env!.Keys.ShouldBe(["OTOMO_RUN_ID", "MCP_TOOL_TIMEOUT"]);
        spec.Env["MCP_TOOL_TIMEOUT"].ShouldBe("86400000");

        adapter.BuildStart(Context(config with { PermissionMode = ExternalPermissionMode.BypassAll })).Command.ShouldContain("--permission-mode bypassPermissions");
        adapter.BuildStart(Context(config with { PermissionMode = ExternalPermissionMode.BypassAll })).Command.ShouldNotContain("--allowedTools");
        // otomo's own MCP tools are approved by otomo's server, so Claude Code neither asks nor refuses them (D79).
        adapter.BuildStart(Context(config with { PermissionMode = ExternalPermissionMode.AcceptEdits })).Command.ShouldContain("--permission-mode acceptEdits --allowedTools mcp__otomo");
        adapter.BuildStart(Context(config with { PermissionMode = ExternalPermissionMode.AcceptEdits })).Command.ShouldNotContain("--resume");

        var files = adapter.BuildFiles(Context(config));
        files.Select(f => f.Path).ShouldBe([$"{dir}/instructions.md", $"{dir}/mcp.json"]);
        files[0].Content.ShouldBe("Be brief.");
        var mcp = JsonElement.Parse(files[1].Content).GetProperty("mcpServers").GetProperty("otomo");
        mcp.GetProperty("type").GetString().ShouldBe("http");
        mcp.GetProperty("url").GetString().ShouldBe("http://127.0.0.1:7001/mcp");
        mcp.GetProperty("headers").GetProperty("X-Otomo-Run").GetString().ShouldBe(RunId.ToString());
        adapter.ResumeCommand("5d1c7a52").ShouldBe(["claude", "--resume", "5d1c7a52"]);
    }

    [Fact]
    public void Codex_runs_exec_json_without_approvals_and_with_the_otomo_mcp_server()
    {
        var adapter = new CodexAdapter();
        var config = new ExternalCliConfig { Cli = ExternalCliKind.Codex, Model = "gpt-5-codex" };
        var spec = adapter.BuildStart(Context(config, session: "0199a213"));
        spec.Command.ShouldBe("export PATH=\"$PATH:/otomo/accounts/codex/cli/bin\"; exec codex exec --json --skip-git-repo-check --sandbox danger-full-access -c 'approval_policy=\"never\"' "
            + "-c 'mcp_servers.otomo.url=\"http://127.0.0.1:7001/mcp\"' "
            + $"-c 'mcp_servers.otomo.http_headers={{ \"X-Otomo-Run\" = \"{RunId}\" }}' -c mcp_servers.otomo.tool_timeout_sec=86400 -m gpt-5-codex resume 0199a213 -");
        spec.Stdin.ShouldBe("Summarize 'notes.md'");
        adapter.BuildFiles(Context(config)).ShouldHaveSingleItem().Path.ShouldBe("/home/agent/.codex/AGENTS.md");
        adapter.ResumeCommand("0199a213").ShouldBe(["codex", "resume", "0199a213"]);
    }

    [Theory]
    [InlineData(ExternalCliKind.ClaudeCode, new[] { "ANTHROPIC_API_KEY" })]
    [InlineData(ExternalCliKind.Codex, new[] { "CODEX_API_KEY", "OPENAI_API_KEY" })]
    public void An_api_key_goes_only_into_the_process_environment(ExternalCliKind cli, string[] variables)
    {
        IExternalCliAdapter adapter = cli == ExternalCliKind.Codex ? new CodexAdapter() : new ClaudeCodeAdapter();
        var ctx = Context(new ExternalCliConfig { Cli = cli, Auth = ExternalCliAuth.ApiKey, ApiKeySecretId = Guid.CreateVersion7() }, apiKey: "sk-test-secret-value");
        var spec = adapter.BuildStart(ctx);
        foreach (var name in variables)
        {
            spec.Env![name].ShouldBe("sk-test-secret-value");
        }
        spec.Command.ShouldNotContain("sk-test-secret-value");
        spec.Stdin!.ShouldNotContain("sk-test-secret-value");
        adapter.BuildFiles(ctx).ShouldAllBe(f => !f.Content.Contains("sk-test-secret-value"));
        ctx.ToString().ShouldNotContain("sk-test-secret-value");
        // A subscription agent never gets the key, even when one is passed by mistake.
        adapter.BuildStart(ctx with { Config = ctx.Config with { Auth = ExternalCliAuth.Subscription } }).Env!.Keys.Where(k => k != "MCP_TOOL_TIMEOUT").ShouldBe(["OTOMO_RUN_ID"]);
    }

    [Theory]
    [InlineData("/home/agent/workspace/shots/a.png", true)]
    [InlineData("/home/agent/.claude/projects/-home-agent-workspace/s1/tool-results/blob.png", true)]
    [InlineData("/home/agent/.claude/.credentials.json", false)]
    [InlineData("/home/agent/.claude/projects/-home-agent-workspace/s1.jsonl", false)]
    [InlineData("/home/agent/workspace/../.ssh/id.png", false)]
    [InlineData("/home/agent/workspace-other/a.png", false)]
    [InlineData("/otomo/accounts/claude-code/token", false)]
    [InlineData("/etc/passwd", false)]
    public void Tool_result_images_are_read_only_from_the_workspace_and_claude_codes_tool_results(string path, bool readable) =>
        CliToolImages.IsReadable(path).ShouldBe(readable);

    [Fact]
    public void The_type_of_a_tool_result_image_comes_from_its_bytes()
    {
        CliToolImages.TypeOf([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0])!.Value.MimeType.ShouldBe("image/png");
        CliToolImages.TypeOf([0xFF, 0xD8, 0xFF, 0xE0])!.Value.MimeType.ShouldBe("image/jpeg");
        CliToolImages.TypeOf("GIF89a.."u8)!.Value.MimeType.ShouldBe("image/gif");
        CliToolImages.TypeOf("RIFF1234WEBPVP8 "u8)!.Value.MimeType.ShouldBe("image/webp");
        CliToolImages.TypeOf("<svg xmlns='http://www.w3.org/2000/svg'/>"u8).ShouldBeNull();
        CliToolImages.TypeOf([]).ShouldBeNull();
    }

    [Fact]
    public void Shell_words_are_quoted()
    {
        ExternalCliAdapterBase.ShellLine(["claude", "a b", "it's", "--x=1", "", "$HOME"]).ShouldBe("claude 'a b' 'it'\\''s' --x=1 '' '$HOME'");
    }
}
