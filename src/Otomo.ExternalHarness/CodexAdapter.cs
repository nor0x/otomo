using System.Globalization;
using System.Text.Json;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Runtime;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>
/// OpenAI Codex CLI with <c>codex exec --json</c> (spec 08 §5; event shapes of Codex CLI 0.177.4, §9.1). Approval policy
/// <c>never</c> and sandbox mode <c>danger-full-access</c>: the container is the boundary, and <see cref="ExternalPermissionMode.AskOtomo"/>
/// falls back to "accept edits" behavior (§6.4). Instructions go to <c>~/.codex/AGENTS.md</c>; the otomo MCP server is set
/// with <c>-c mcp_servers.otomo.*</c> overrides, so every run carries its own <c>X-Otomo-Run</c> header (§9.1).
/// </summary>
public sealed class CodexAdapter : ExternalCliAdapterBase
{
    public const string Source = "codex";

    public override ExternalCliKind Kind => ExternalCliKind.Codex;

    public override CliInstallSpec Install { get; } = new(
        "@openai/codex",
        "codex",
        [$"{SandboxdApi.HomePath}/.codex/auth.json"],
        ["CODEX_API_KEY", "OPENAI_API_KEY"],
        ["codex", "login", "--device-auth"],
        "~/.agents/skills");

    /// <summary>The fixtures and the <c>exec --json</c> mapping follow Codex CLI 0.177.4 (spec 08 §9.1).</summary>
    public override CliVersionRange TestedVersions { get; } = new("0.177.4", "0.177.4");

    /// <summary>Turns off Codex's own update check and notice: otomo is the only thing that changes the installed version (spec 28 §6.12).</summary>
    public const string DisableUpdateCheck = "check_for_update_on_startup=false";

    public override IReadOnlyList<CliFile> BuildFiles(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return [new CliFile($"{SandboxdApi.HomePath}/.codex/AGENTS.md", ctx.Instructions)];
    }

    public override ProcessStartSpec BuildStart(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var config = ctx.Config;
        var args = new List<string>
        {
            Install.Binary, "exec", "--json", "--skip-git-repo-check",
            "--sandbox", "danger-full-access",
            "-c", "approval_policy=\"never\"",
            "-c", DisableUpdateCheck,
            "-c", $"mcp_servers.otomo.url=\"{ctx.McpUrl}\"",
            "-c", $"mcp_servers.otomo.http_headers={{ \"X-Otomo-Run\" = \"{ctx.RunId}\" }}",
            "-c", string.Create(CultureInfo.InvariantCulture, $"mcp_servers.otomo.tool_timeout_sec={OtomoToolTimeout.TotalSeconds:0}"),
        };
        if (!string.IsNullOrWhiteSpace(config.Model))
        {
            args.AddRange(["-m", config.Model]);
        }
        args.AddRange(config.ExtraArgs);
        if (!string.IsNullOrEmpty(ctx.SessionId))
        {
            args.AddRange(["resume", ctx.SessionId]);
        }
        args.Add("-"); // the prompt comes on stdin
        return new ProcessStartSpec
        {
            Command = AccountPath + " exec " + ShellLine(args),
            Shell = true,
            Cwd = SandboxdApi.WorkspacePath,
            Env = Environment(ctx),
            EnvFiles = EnvFiles(ctx),
            Stdin = ctx.Prompt,
            Name = ExternalProcessNames.Run(ctx.RunId),
        };
    }

    public override IReadOnlyList<string> ResumeCommand(string? sessionId) =>
        string.IsNullOrEmpty(sessionId) ? [Install.Binary, "-c", DisableUpdateCheck] : [Install.Binary, "-c", DisableUpdateCheck, "resume", sessionId];

    /// <summary>
    /// A subscription account's <c>auth.json</c> is linked into the agent's <c>~/.codex</c>; Codex writes refreshed tokens
    /// onto the link's target, the shared account volume (D82). The rest of <c>~/.codex</c> stays the agent's own.
    /// </summary>
    public override CliAccountSpec AccountSpec(CliAccountAuth auth) => auth == CliAccountAuth.Subscription
        ? new CliAccountSpec([new CliLink(AuthPath, CliAccountPaths.CodexAuth)], new Dictionary<string, string>())
        : CliAccountSpec.None;

    /// <summary>How much of the end of a session log is read for its limits (spec 28 §6.7).</summary>
    public const int RolloutTailBytes = 64 * 1024;

    /// <summary>
    /// <c>codex exec --json</c> has no limits; the session log (<c>~/.codex/sessions/YYYY/MM/DD/rollout-*-&lt;thread&gt;.jsonl</c>)
    /// has them in its <c>token_count</c> events. Reads its last 64 KB; a compressed log (<c>.jsonl.zst</c>) is skipped.
    /// </summary>
    public override async Task<IReadOnlyList<LimitWindow>?> ReadLimitsAsync(ISandboxSession sandbox, string? sessionId, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 100 || sessionId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return null;
        }
        var found = await sandbox.ExecAsync(new ExecRequest
        {
            Command = $"find {Quote(SessionsPath)} -type f -name {Quote($"rollout-*-{sessionId}.jsonl")} 2>/dev/null | sort | tail -n 1",
            TimeoutSeconds = 30,
            MaxOutputBytes = 4096,
        }, ct);
        var path = found.Stdout.Trim();
        if (found.ExitCode != 0 || path.Length == 0 || !path.StartsWith(SessionsPath + "/", StringComparison.Ordinal))
        {
            return null;
        }
        var stat = await sandbox.StatAsync(path, ct);
        var offset = Math.Max(0, stat.Size - RolloutTailBytes);
        var content = await sandbox.ReadFileAsync(path, offset, RolloutTailBytes, ct);
        var text = System.Text.Encoding.UTF8.GetString(content.Data);
        if (offset > 0 && text.IndexOf('\n', StringComparison.Ordinal) is var cut and >= 0)
        {
            text = text[(cut + 1)..]; // the first line is cut
        }
        return CliLimits.FromCodexRollout(text, now);
    }

    /// <summary>Codex's session logs in the agent's home (the agent's own <c>~/.codex</c>, spec 28 §6.4).</summary>
    public static string SessionsPath => $"{SandboxdApi.HomePath}/.codex/sessions";

    /// <summary>Codex's credential in the agent's home.</summary>
    public static string AuthPath => $"{SandboxdApi.HomePath}/.codex/auth.json";

    public override void Map(CliEvent evt, ExternalMappingContext map)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ArgumentNullException.ThrowIfNull(map);
        var json = evt.Json;
        switch (evt.Type)
        {
            case "thread.started" when evt.String("thread_id") is { Length: > 0 } thread:
                map.SessionStarted(thread, null);
                break;
            case "turn.started":
                break;
            case "item.started" or "item.updated" or "item.completed" when json.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object:
                MapItem(evt.Type, item, map);
                break;
            case "turn.completed":
                if (json.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    map.Usage(ClaudeCodeAdapter.Long(usage, "input_tokens"), ClaudeCodeAdapter.Long(usage, "output_tokens"),
                        ClaudeCodeAdapter.Long(usage, "cached_input_tokens"), null);
                }
                map.Completed(true, null);
                break;
            case "turn.failed":
                var failure = json.TryGetProperty("error", out var err) ? ClaudeCodeAdapter.Str(err, "message") : null;
                failure ??= "Codex ended the turn with an error.";
                map.Error(ExternalCliErrorText.Classify(failure), failure);
                map.Completed(false, failure);
                break;
            case "error":
                var message = evt.String("message") ?? "Codex reported an error.";
                map.Error(ExternalCliErrorText.Classify(message), message);
                break;
            case CliEvent.Text:
                if (!string.IsNullOrEmpty(evt.Line))
                {
                    map.Unmapped(Source, JsonSerializer.SerializeToElement(new { type = "text", line = evt.Line }));
                }
                break;
            default:
                map.Unmapped(Source, json.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement(new { }) : json);
                break;
        }
    }

    /// <summary>The text and image blocks of an MCP tool result (other blocks are named); other results as JSON.</summary>
    private static IReadOnlyList<CliToolContent> McpResultContent(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            return [.. content.EnumerateArray().Select(c => ClaudeCodeAdapter.Str(c, "type") switch
            {
                "text" => new CliToolContent(ClaudeCodeAdapter.Str(c, "text") ?? ""),
                "image" => new CliToolContent("[image]", new CliImage(CliToolImages.Decode(c, "data"), null)),
                var type => new CliToolContent($"[{type ?? "content"}]"),
            })];
        }
        return [new CliToolContent(result.ValueKind == JsonValueKind.String ? result.GetString() ?? "" : result.GetRawText())];
    }

    /// <summary>Codex items have no message IDs: everything of one turn between tool results forms one assistant entry.</summary>
    private const string TurnMessage = "turn";

    private static void MapItem(string phase, JsonElement item, ExternalMappingContext map)
    {
        var id = ClaudeCodeAdapter.Str(item, "id") ?? "item";
        var completed = phase == "item.completed";
        var status = ClaudeCodeAdapter.Str(item, "status");
        switch (ClaudeCodeAdapter.Str(item, "type"))
        {
            case "agent_message":
                if (completed && ClaudeCodeAdapter.Str(item, "text") is { Length: > 0 } text)
                {
                    map.Text(TurnMessage, text);
                }
                break;
            case "reasoning":
                if (completed && ClaudeCodeAdapter.Str(item, "text") is { Length: > 0 } reasoning)
                {
                    map.Reasoning(TurnMessage, reasoning);
                }
                break;
            case "command_execution":
                map.ToolCall(TurnMessage, id, "command_execution", JsonSerializer.SerializeToElement(new { command = ClaudeCodeAdapter.Str(item, "command") ?? "" }));
                if (completed)
                {
                    var exit = item.TryGetProperty("exit_code", out var e) && e.TryGetInt32(out var code) ? code : (int?)null;
                    map.ToolResult(id, status == "failed" || exit is not (null or 0), ClaudeCodeAdapter.Str(item, "aggregated_output") ?? "");
                }
                break;
            case "file_change":
                if (completed)
                {
                    var changes = item.TryGetProperty("changes", out var c) ? c : JsonSerializer.SerializeToElement(Array.Empty<object>());
                    map.ToolCall(TurnMessage, id, "file_change", JsonSerializer.SerializeToElement(new { changes }));
                    var summary = changes.ValueKind == JsonValueKind.Array
                        ? string.Join('\n', changes.EnumerateArray().Select(x => $"{ClaudeCodeAdapter.Str(x, "kind") ?? "update"} {ClaudeCodeAdapter.Str(x, "path")}"))
                        : "";
                    map.ToolResult(id, status == "failed", summary);
                }
                break;
            case "mcp_tool_call":
                map.ToolCall(TurnMessage, id, "mcp_tool_call", JsonSerializer.SerializeToElement(new
                {
                    server = ClaudeCodeAdapter.Str(item, "server"),
                    tool = ClaudeCodeAdapter.Str(item, "tool"),
                    arguments = item.TryGetProperty("arguments", out var a) ? a : default(JsonElement?),
                }));
                if (completed)
                {
                    var error = item.TryGetProperty("error", out var er) && er.ValueKind == JsonValueKind.Object ? ClaudeCodeAdapter.Str(er, "message") : null;
                    IReadOnlyList<CliToolContent> result = error is not null ? [new CliToolContent(error)]
                        : item.TryGetProperty("result", out var r) && r.ValueKind != JsonValueKind.Null ? McpResultContent(r) : [];
                    map.ToolResult(id, status == "failed" || error is not null, result);
                }
                break;
            case "web_search":
                if (completed)
                {
                    map.ToolCall(TurnMessage, id, "web_search", JsonSerializer.SerializeToElement(new { query = ClaudeCodeAdapter.Str(item, "query") ?? "" }));
                    map.ToolResult(id, false, "");
                }
                break;
            case "todo_list" when item.TryGetProperty("items", out var todos) && todos.ValueKind == JsonValueKind.Array:
                map.Plan([.. todos.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Select(t => new CliPlanItem(
                    ClaudeCodeAdapter.Str(t, "text") ?? "",
                    t.TryGetProperty("completed", out var done) && done.ValueKind == JsonValueKind.True ? PlanItemStatus.Done : PlanItemStatus.Pending))]);
                break;
            case "error":
                if (completed)
                {
                    map.Error(ExternalCliErrors.CliError, ClaudeCodeAdapter.Str(item, "message") ?? "Codex reported an error.");
                }
                break;
            default:
                if (completed)
                {
                    map.Unmapped(Source, item);
                }
                break;
        }
    }
}
