using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Runtime;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>
/// Claude Code in print mode with stream-JSON input and output (spec 08 §5; shapes of Claude Code 2.1.346, §9.1).
/// Instructions and the otomo MCP server go in files of the run's folder; with <see cref="ExternalPermissionMode.AskOtomo"/>
/// permission prompts go to <c>mcp__otomo__permission_prompt</c> (§6.4).
/// </summary>
public sealed class ClaudeCodeAdapter : ExternalCliAdapterBase
{
    public const string Source = "claude-code";
    public const string PermissionPromptTool = "mcp__otomo__permission_prompt";

    /// <summary>
    /// Every tool of otomo's MCP server: allowed without Claude Code's own prompt, because otomo's server applies the
    /// agent's approval policy to them under their own names (D79).
    /// </summary>
    public const string OtomoTools = "mcp__otomo";

    public override ExternalCliKind Kind => ExternalCliKind.ClaudeCode;

    public override CliInstallSpec Install { get; } = new(
        "@anthropic-ai/claude-code",
        "claude",
        [$"{SandboxdApi.HomePath}/.claude/.credentials.json"],
        ["ANTHROPIC_API_KEY"],
        ["claude", "auth", "login"],
        "~/.claude/skills");

    /// <summary>The fixtures and the stream-JSON mapping follow Claude Code 2.1.346 (spec 08 §9.1).</summary>
    public override CliVersionRange TestedVersions { get; } = new("2.1.346", "2.1.346");

    /// <summary>Turns off Claude Code's own updater: otomo is the only thing that changes the installed version (spec 28 §6.12).</summary>
    public const string DisableUpdaterEnv = "DISABLE_AUTOUPDATER";

    public override IReadOnlyList<CliFile> BuildFiles(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var mcp = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["otomo"] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = ctx.McpUrl,
                    ["headers"] = new JsonObject { ["X-Otomo-Run"] = ctx.RunId.ToString() },
                },
            },
        };
        return
        [
            new CliFile($"{ctx.RunDirectory}/instructions.md", ctx.Instructions),
            new CliFile($"{ctx.RunDirectory}/mcp.json", mcp.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" })),
        ];
    }

    public override ProcessStartSpec BuildStart(ExternalRunContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var config = ctx.Config;
        var args = new List<string> { Install.Binary, "-p", "--output-format", "stream-json", "--input-format", "stream-json", "--verbose" };
        if (!string.IsNullOrEmpty(ctx.SessionId))
        {
            args.AddRange(["--resume", ctx.SessionId]);
        }
        if (!string.IsNullOrWhiteSpace(config.Model))
        {
            args.AddRange(["--model", config.Model]);
        }
        args.AddRange(["--append-system-prompt-file", $"{ctx.RunDirectory}/instructions.md", "--mcp-config", $"{ctx.RunDirectory}/mcp.json"]);
        switch (config.PermissionMode)
        {
            case ExternalPermissionMode.BypassAll:
                args.AddRange(["--permission-mode", "bypassPermissions"]);
                break;
            case ExternalPermissionMode.AcceptEdits:
                // Edits are allowed; anything else that would prompt is denied (print mode has nobody to ask).
                // otomo's own tools are approved by otomo's server (D79).
                args.AddRange(["--permission-mode", "acceptEdits", "--allowedTools", OtomoTools]);
                break;
            default:
                args.AddRange(["--permission-mode", "default", "--permission-prompt-tool", PermissionPromptTool, "--allowedTools", OtomoTools]);
                break;
        }
        args.AddRange(config.ExtraArgs);
        var message = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ctx.Prompt }),
            },
            ["parent_tool_use_id"] = null,
        };
        return new ProcessStartSpec
        {
            Command = AccountPath + " exec " + ShellLine(args),
            Shell = true,
            Cwd = SandboxdApi.WorkspacePath,
            Env = new Dictionary<string, string>(Environment(ctx), StringComparer.Ordinal)
            {
                ["MCP_TOOL_TIMEOUT"] = ((long)OtomoToolTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                [DisableUpdaterEnv] = "1",
            },
            EnvFiles = EnvFiles(ctx),
            Stdin = message.ToJsonString() + "\n",
            Name = ExternalProcessNames.Run(ctx.RunId),
        };
    }

    public override IReadOnlyList<string> ResumeCommand(string? sessionId) =>
        string.IsNullOrEmpty(sessionId) ? [Install.Binary] : [Install.Binary, "--resume", sessionId];

    /// <summary>A subscription account's long-lived token reaches the CLI through an env file (D82); an API-key account through the key.</summary>
    public override CliAccountSpec AccountSpec(CliAccountAuth auth) => auth == CliAccountAuth.Subscription
        ? new CliAccountSpec([], new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = CliAccountPaths.ClaudeToken })
        : CliAccountSpec.None;

    public override void Map(CliEvent evt, ExternalMappingContext map)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ArgumentNullException.ThrowIfNull(map);
        var json = evt.Json;
        switch (evt.Type)
        {
            case "system" when evt.String("subtype") == "init":
                if (evt.String("session_id") is { Length: > 0 } session)
                {
                    map.SessionStarted(session, evt.String("model"));
                }
                break;
            case "assistant" when json.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object:
                MapAssistant(evt, message, map);
                break;
            case "user" when json.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object:
                MapUser(message, map);
                break;
            case "result":
                MapResult(evt, map);
                break;
            case "rate_limit_event" when json.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object:
                // The account's plan limits (spec 28 §6.7): every window in unifiedWindows, or one at the top level.
                map.Limit(CliLimits.FromClaudeRateLimitInfo(info, map.Now));
                break;
            case "stream_event":
                // Partial messages (only with --include-partial-messages): the whole message follows as "assistant".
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

    private static void MapAssistant(CliEvent evt, JsonElement message, ExternalMappingContext map)
    {
        var id = message.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()! : evt.String("uuid") ?? "assistant";
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                switch (Str(block, "type"))
                {
                    case "text" when Str(block, "text") is { Length: > 0 } text:
                        map.Text(id, text);
                        break;
                    case "thinking" when Str(block, "thinking") is { Length: > 0 } thinking:
                        map.Reasoning(id, thinking);
                        break;
                    case "tool_use" when Str(block, "id") is { } callId:
                        var name = Str(block, "name") ?? "tool";
                        var input = block.TryGetProperty("input", out var inp) ? inp : JsonSerializer.SerializeToElement(new { });
                        map.ToolCall(id, callId, name, input);
                        if (name == "TodoWrite" && Todos(input) is { } plan)
                        {
                            map.Plan(plan);
                        }
                        break;
                }
            }
        }
        if (evt.String("error") is { } error)
        {
            map.Error(ExternalCliErrors.CliError, $"Claude Code reported an error: {error}.");
        }
    }

    private static void MapUser(JsonElement message, ExternalMappingContext map)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return; // a replayed prompt
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "tool_result" && Str(block, "tool_use_id") is { } callId)
            {
                var isError = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                map.ToolResult(callId, isError, ResultContent(block));
            }
        }
    }

    private static void MapResult(CliEvent evt, ExternalMappingContext map)
    {
        var json = evt.Json;
        if (evt.String("session_id") is { Length: > 0 } session)
        {
            map.SessionStarted(session, null);
        }
        long input = 0, output = 0, cached = 0;
        if (json.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            input = Long(usage, "input_tokens") + Long(usage, "cache_creation_input_tokens") + Long(usage, "cache_read_input_tokens");
            output = Long(usage, "output_tokens");
            cached = Long(usage, "cache_read_input_tokens");
        }
        decimal? cost = json.TryGetProperty("total_cost_usd", out var c) && c.TryGetDecimal(out var usd) ? usd : null;
        map.Usage(input, output, cached, cost);
        var isError = (json.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True) || evt.String("subtype") is { } sub && sub != "success";
        string? message = null;
        if (isError)
        {
            var errors = json.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array
                ? string.Join("; ", list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()))
                : null;
            message = !string.IsNullOrWhiteSpace(errors) ? errors
                : evt.String("result") is { Length: > 0 } result ? result
                : string.Create(CultureInfo.InvariantCulture, $"Claude Code ended the turn with {evt.String("subtype") ?? "an error"}.");
            map.Error(ExternalCliErrorText.Classify(message), message);
        }
        map.Completed(!isError, message);
    }

    private static List<CliPlanItem>? Todos(JsonElement input)
    {
        if (!input.TryGetProperty("todos", out var todos) || todos.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        return [.. todos.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Select(t => new CliPlanItem(
            Str(t, "content") ?? Str(t, "activeForm") ?? "",
            Str(t, "status") switch { "completed" => PlanItemStatus.Done, "in_progress" => PlanItemStatus.InProgress, _ => PlanItemStatus.Pending }))];
    }

    /// <summary>
    /// A tool result's content: a string, or the text and image blocks of an array (other blocks are named). Claude Code
    /// follows an image block with a text block that names the file it kept the image in; the two are one image.
    /// </summary>
    private static List<CliToolContent> ResultContent(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content))
        {
            return [];
        }
        if (content.ValueKind != JsonValueKind.Array)
        {
            return [new CliToolContent(content.ValueKind == JsonValueKind.String ? content.GetString() ?? "" : content.GetRawText())];
        }
        var parts = new List<CliToolContent>();
        foreach (var part in content.EnumerateArray())
        {
            switch (Str(part, "type"))
            {
                case "text":
                    var text = Str(part, "text") ?? "";
                    if (CliToolImages.SourcePath(text) is not { } path)
                    {
                        parts.Add(new CliToolContent(text));
                    }
                    else if (parts.Count > 0 && parts[^1] is { Image: { Path: null } image } previous)
                    {
                        parts[^1] = new CliToolContent(previous.Text + "\n" + text, image with { Path = path });
                    }
                    else
                    {
                        parts.Add(new CliToolContent(text, new CliImage(null, path)));
                    }
                    break;
                case "image":
                    var data = part.TryGetProperty("source", out var source) ? CliToolImages.Decode(source, "data") : null;
                    parts.Add(new CliToolContent("[image]", new CliImage(data, null)));
                    break;
                case { } type:
                    parts.Add(new CliToolContent($"[{type}]"));
                    break;
            }
        }
        return parts;
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
}

/// <summary>Names of the processes otomo starts for external CLIs, so a rerun finds them by name.</summary>
public static class ExternalProcessNames
{
    public static string Run(Guid runId) => $"otomo-run-{runId:N}";
}
