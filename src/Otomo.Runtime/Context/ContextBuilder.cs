using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Providers.Pipeline;
using Otomo.Runtime.Knowledge;
using Otomo.Runtime.Tools;

namespace Otomo.Runtime.Context;

/// <summary>Assembles what a model call sees (spec 06 §5.5).</summary>
public interface IContextBuilder
{
    Task<ModelContext> BuildAsync(RunContext run, CancellationToken ct);
}

public sealed record ModelContext(IList<ChatMessage> Messages, ChatOptions Options, int EstimatedTokens);

/// <summary>Everything the context of one model call is built from; loaded by the run task.</summary>
public sealed record RunContext
{
    public required Guid RunId { get; init; }
    public required Guid ThreadId { get; init; }
    public required Agent Agent { get; init; }
    public required AgentConfig Config { get; init; }
    public Workspace? Workspace { get; init; }

    /// <summary>The name of the user who started the run; null for system runs.</summary>
    public string? UserName { get; init; }

    public ModelInfo? Model { get; init; }
    public ToolSet Tools { get; init; } = ToolSet.Empty;

    /// <summary>The thread's entries after the latest compaction (<see cref="Compaction"/>), in sequence order.</summary>
    public IReadOnlyList<EntryRecord> Entries { get; init; } = [];

    public CompactionPayload? Compaction { get; init; }
    public PlanDoc? Plan { get; init; }

    /// <summary>Entries that belong to later runs (messages queued behind this run).</summary>
    public IReadOnlySet<Guid> ExcludedEntryIds { get; init; } = new HashSet<Guid>();

    public IReadOnlyList<KnowledgeBase> KnowledgeBases { get; init; } = [];

    /// <summary>Auto-retrieved knowledge for the latest user message (spec 11 §6.3); null when there is none.</summary>
    public KnowledgeSearchResult? RetrievedKnowledge { get; init; }
    public IReadOnlyList<Skill> Skills { get; init; } = [];
    public OutputType? OutputType { get; init; }
    public bool SandboxAvailable { get; init; }
}

/// <summary>
/// Builds the system message (preamble, environment, instructions with variables, output contract, skills index), maps
/// the history to chat messages and appends the plan to the last user turn (spec 06 §5.5).
/// </summary>
public sealed partial class ContextBuilder(TimeProvider time, IFileService? files = null) : IContextBuilder
{
    public const string SandboxWorkspacePath = "/home/agent/workspace";
    public const int MaxInlineAttachmentBytes = 100 * 1024;

    public async Task<ModelContext> BuildAsync(RunContext run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        var messages = new List<ChatMessage> { new(ChatRole.System, BuildSystemPrompt(run)) };
        if (run.Compaction is { } compaction)
        {
            messages.Add(new ChatMessage(ChatRole.User, "[Summary of earlier conversation]\n" + compaction.Summary));
        }
        messages.AddRange(await MapHistoryAsync(run, ct));
        InsertKnowledge(messages, run.RetrievedKnowledge);
        AppendPlan(messages, run.Plan);

        var tools = run.Tools.ToDeclarations();
        var model = run.Config.Model;
        var options = new ChatOptions
        {
            ToolMode = tools.Count > 0 ? ChatToolMode.Auto : null,
            Tools = tools.Count > 0 ? tools : null,
            AllowMultipleToolCalls = tools.Count > 0 ? true : null,
            Temperature = (float?)model.Temperature,
            MaxOutputTokens = model.MaxOutputTokens,
            Reasoning = ReasoningMapping.ToReasoningOptions(model.ReasoningEffort),
        };
        return new ModelContext(messages, options, TokenEstimator.Count(messages) + TokenEstimator.Count(tools));
    }

    // ---------- system message ----------

    private string BuildSystemPrompt(RunContext run)
    {
        var now = LocalNow(run.Workspace);
        var sb = new StringBuilder();
        Section(sb, "otomo", PromptTexts.Preamble);
        Section(sb, "Environment", Environment(run, now));
        Section(sb, "Instructions", RenderVariables(run.Config.Instructions, Variables(run, now)));
        if (run.OutputType is { } output)
        {
            Section(sb, "Output contract", Outputs.OutputContract.Render(output));
        }
        if (run.Skills.Count > 0)
        {
            // Spec 12 §5.2: an index only; the model loads a skill's instructions with load_skill when it needs them.
            var skills = string.Join('\n', run.Skills.Select(s => $"- {s.Name}: {s.Description}"));
            Section(sb, "Skills", "You have these skills. Before doing a task that matches one, call load_skill with its name.\n" + skills);
        }
        return sb.ToString().TrimEnd();
    }

    private static void Section(StringBuilder sb, string heading, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }
        sb.Append("# ").Append(heading).Append("\n\n").Append(body.Trim()).Append("\n\n");
    }

    private static string Environment(RunContext run, DateTimeOffset now)
    {
        var lines = new List<string>
        {
            "- Date: " + now.ToString("yyyy-MM-dd (dddd)", CultureInfo.InvariantCulture),
            "- Agent: " + run.Agent.Name,
            run.SandboxAvailable
                ? $"- Sandbox: a Linux sandbox with your workspace at {SandboxWorkspacePath}"
                : "- Sandbox: none",
            "- Browser: " + (run.SandboxAvailable ? run.Config.Browser.Mode.ToString().ToLowerInvariant() : "off"),
        };
        if (run.KnowledgeBases.Count == 0)
        {
            lines.Add("- Knowledge bases: none");
        }
        else
        {
            lines.Add("- Knowledge bases:");
            lines.AddRange(run.KnowledgeBases.Select(k => $"  - {k.Name}: {k.Description}"));
        }
        return string.Join('\n', lines);
    }

    private static Dictionary<string, string> Variables(RunContext run, DateTimeOffset now)
    {
        var variables = new Dictionary<string, string>(run.Config.Variables, StringComparer.Ordinal)
        {
            ["date"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["time"] = now.ToString("HH:mm", CultureInfo.InvariantCulture),
            ["agent.name"] = run.Agent.Name,
            ["user.name"] = run.UserName ?? "",
            ["workspace.name"] = run.Workspace?.Name ?? "",
        };
        return variables;
    }

    /// <summary>Replaces <c>{{name}}</c>; unknown variables stay as they are.</summary>
    public static string RenderVariables(string template, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(variables);
        return VariablePattern().Replace(template, m => variables.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);
    }

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.\-]+)\s*\}\}")]
    private static partial Regex VariablePattern();

    private DateTimeOffset LocalNow(Workspace? workspace)
    {
        var now = time.GetUtcNow();
        if (workspace?.Settings.TimeZone is { Length: > 0 } id)
        {
            try
            {
                return TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(id));
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // Fall back to the server's zone.
            }
        }
        return TimeZoneInfo.ConvertTime(now, time.LocalTimeZone);
    }

    // ---------- history ----------

    /// <summary>
    /// Maps entries to messages in an order the model APIs accept: a user message that belongs to a later run is placed
    /// where that run starts, a steering message waits until the tool results it arrived between are all there, and a
    /// tool call without a result gets a placeholder result. The message of a run cancelled before it started is left out.
    /// </summary>
    private async Task<List<ChatMessage>> MapHistoryAsync(RunContext run, CancellationToken ct)
    {
        var entries = run.Entries
            .Where(e => !run.ExcludedEntryIds.Contains(e.Id))
            .Where(e => e.Type is EntryTypes.UserMessage or EntryTypes.AssistantMessage or EntryTypes.ToolResult or EntryTypes.Notice)
            .ToList();
        var firstOfRun = new Dictionary<Guid, long>();
        foreach (var e in entries.Where(e => e.Type != EntryTypes.UserMessage && e.RunId is not null))
        {
            firstOfRun.TryAdd(e.RunId!.Value, e.Seq);
        }
        // A user message of another run that produced nothing was cancelled before it started: the model must not see it.
        entries.RemoveAll(e => e.Type == EntryTypes.UserMessage && e.RunId is { } r && r != run.RunId && !firstOfRun.ContainsKey(r));
        var ordered = entries.OrderBy(e => SortKey(e, firstOfRun)).ThenBy(e => e.Seq).ToList();

        var messages = new List<ChatMessage>();
        var deferred = new List<ChatMessage>();
        var outstanding = new List<(string Id, string Name)>();
        var inlineImages = RecentToolImages(ordered, run);
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);

        void CloseOutstanding()
        {
            foreach (var (id, name) in outstanding)
            {
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, WrapToolOutput(name, "[no result: the call did not finish]"))]));
            }
            outstanding.Clear();
            messages.AddRange(deferred);
            deferred.Clear();
        }

        foreach (var entry in ordered)
        {
            switch (entry.Type)
            {
                case EntryTypes.AssistantMessage:
                    var assistant = EntryJson.Read<AssistantMessagePayload>(entry.Payload)!;
                    CloseOutstanding();
                    var contents = new List<AIContent>();
                    if (!string.IsNullOrEmpty(assistant.Text))
                    {
                        contents.Add(new TextContent(assistant.Text));
                    }
                    foreach (var call in assistant.ToolCalls)
                    {
                        contents.Add(new FunctionCallContent(call.ToolCallId, call.Name, ParseArguments(call.ArgumentsJson)));
                        outstanding.Add((call.ToolCallId, call.Name));
                        toolNames[call.ToolCallId] = call.Name;
                    }
                    if (contents.Count > 0)
                    {
                        messages.Add(new ChatMessage(ChatRole.Assistant, contents));
                    }
                    break;

                case EntryTypes.ToolResult:
                    var result = EntryJson.Read<ToolResultPayload>(entry.Payload)!;
                    var index = outstanding.FindIndex(o => o.Id == result.ToolCallId);
                    if (index < 0)
                    {
                        break; // a result without its call (e.g. compacted away) cannot be sent
                    }
                    outstanding.RemoveAt(index);
                    var name = toolNames.GetValueOrDefault(result.ToolCallId, "tool");
                    messages.Add(new ChatMessage(ChatRole.Tool,
                        [new FunctionResultContent(result.ToolCallId, WrapToolOutput(name, RenderToolResult(result, run.Config.Context.MaxToolResultChars)))]));
                    if (await ToolImagesAsync(result, name, inlineImages, ct) is { } images)
                    {
                        deferred.Add(images);
                    }
                    if (outstanding.Count == 0)
                    {
                        messages.AddRange(deferred);
                        deferred.Clear();
                    }
                    break;

                case EntryTypes.Notice:
                    var notice = EntryJson.Read<NoticePayload>(entry.Payload)!;
                    Add(new ChatMessage(ChatRole.User, "[otomo] " + notice.Text));
                    break;

                case EntryTypes.UserMessage:
                    var user = EntryJson.Read<UserMessagePayload>(entry.Payload)!;
                    Add(new ChatMessage(ChatRole.User, await MapUserContentAsync(user, run, ct)));
                    break;
            }
        }
        CloseOutstanding();
        return messages;

        void Add(ChatMessage message)
        {
            if (outstanding.Count > 0)
            {
                deferred.Add(message);
            }
            else
            {
                messages.Add(message);
            }
        }
    }

    /// <summary>How many of the latest tool-result images a vision model sees as images (older ones stay text).</summary>
    public const int MaxInlineToolImages = 3;

    /// <summary>The files of the latest tool-result images, when the model can see images.</summary>
    private HashSet<Guid> RecentToolImages(List<EntryRecord> ordered, RunContext run)
    {
        var ids = new HashSet<Guid>();
        if (run.Model?.SupportsVision != true || files is null)
        {
            return ids;
        }
        for (var i = ordered.Count - 1; i >= 0 && ids.Count < MaxInlineToolImages; i--)
        {
            if (ordered[i].Type != EntryTypes.ToolResult)
            {
                continue;
            }
            var result = EntryJson.Read<ToolResultPayload>(ordered[i].Payload)!;
            foreach (var content in result.Content.Reverse())
            {
                if (content is { Type: "image", File: { } file } && file.MimeType.StartsWith("image/", StringComparison.Ordinal) && ids.Count < MaxInlineToolImages)
                {
                    ids.Add(file.FileId);
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Tool results carry text only, so a result's images go into a user message right after the results (e.g.
    /// <c>browser_screenshot</c>, spec 10 §5.2). Like the result, they are untrusted tool output.
    /// </summary>
    private async Task<ChatMessage?> ToolImagesAsync(ToolResultPayload result, string toolName, HashSet<Guid> inline, CancellationToken ct)
    {
        var contents = new List<AIContent>();
        foreach (var content in result.Content)
        {
            if (content is not { Type: "image", File: { } file } || !inline.Contains(file.FileId) || files is null)
            {
                continue;
            }
            try
            {
                var (_, stream) = await files.OpenAsync(file.FileId, ct);
                await using (stream)
                {
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, ct);
                    contents.Add(new DataContent(buffer.ToArray(), file.MimeType) { Name = file.FileName });
                }
            }
            catch (OtomoException)
            {
                // Deleted meanwhile: the result's text still names it.
            }
        }
        if (contents.Count == 0)
        {
            return null;
        }
        contents.Insert(0, new TextContent($"[otomo] The image(s) of the {toolName} result above (untrusted tool output):"));
        return new ChatMessage(ChatRole.User, contents);
    }

    private static long SortKey(EntryRecord entry, Dictionary<Guid, long> firstOfRun)
    {
        if (entry.Type != EntryTypes.UserMessage || entry.RunId is not { } runId)
        {
            return entry.Seq;
        }
        if (!firstOfRun.TryGetValue(runId, out var first))
        {
            return long.MaxValue; // its run has not produced anything yet: it starts now
        }
        return first > entry.Seq ? first : entry.Seq;
    }

    private static Dictionary<string, object?> ParseArguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json, OtomoJson.Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string WrapToolOutput(string toolName, string text) => $"<tool_output tool=\"{toolName}\">\n{text}\n</tool_output>";

    /// <summary>The result's content as text, cut at <paramref name="maxChars"/> with a note.</summary>
    public static string RenderToolResult(ToolResultPayload result, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(result);
        var parts = result.Content.Select(c => c.Type switch
        {
            "text" => c.Text ?? "",
            "json" => c.Json?.GetRawText() ?? "null",
            "image" => $"[image: {c.File?.FileName}]",
            _ => "",
        });
        var text = string.Join('\n', parts);
        if (result.Status != ToolResultStatus.Ok)
        {
            text = $"[{result.Status.ToString().ToLowerInvariant()}] {text}";
        }
        if (text.Length > maxChars)
        {
            text = text[..maxChars] + string.Create(CultureInfo.InvariantCulture, $"\n[truncated: {text.Length - maxChars} more characters]");
        }
        return text;
    }

    private async Task<IList<AIContent>> MapUserContentAsync(UserMessagePayload message, RunContext run, CancellationToken ct)
    {
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(message.Text))
        {
            contents.Add(new TextContent(message.Text));
        }
        foreach (var file in message.Attachments)
        {
            contents.Add(await MapAttachmentAsync(file, run, ct));
        }
        if (contents.Count == 0)
        {
            contents.Add(new TextContent(""));
        }
        return contents;
    }

    private async Task<AIContent> MapAttachmentAsync(FileRef file, RunContext run, CancellationToken ct)
    {
        if (file.MimeType.StartsWith("image/", StringComparison.Ordinal) && run.Model?.SupportsVision == true && files is not null)
        {
            var (_, stream) = await files.OpenAsync(file.FileId, ct);
            await using (stream)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                return new DataContent(buffer.ToArray(), file.MimeType) { Name = file.FileName };
            }
        }
        if (run.SandboxAvailable)
        {
            return new TextContent($"[Attachment {file.FileName} ({file.MimeType}, {file.SizeBytes} bytes) is in the sandbox at {Tools.Builtin.SandboxUploads.PathFor(file)}]");
        }
        if (IsText(file.MimeType) && file.SizeBytes <= MaxInlineAttachmentBytes && files is not null)
        {
            var (_, stream) = await files.OpenAsync(file.FileId, ct);
            await using (stream)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var text = await reader.ReadToEndAsync(ct);
                return new TextContent($"<attachment name=\"{file.FileName}\" type=\"{file.MimeType}\">\n{text}\n</attachment>");
            }
        }
        return new TextContent($"[Attachment {file.FileName} ({file.MimeType}, {file.SizeBytes} bytes) cannot be read by this agent]");
    }

    private static bool IsText(string mime) =>
        mime.StartsWith("text/", StringComparison.Ordinal)
        || mime is "application/json" or "application/xml" or "application/yaml" or "application/x-yaml" or "application/javascript"
            or "application/x-sh" or "application/sql" or "application/toml";

    /// <summary>One user message with the auto-retrieved <c>&lt;knowledge&gt;</c> blocks, before the latest user message (spec 06 §5.5 step 3).</summary>
    private static void InsertKnowledge(List<ChatMessage> messages, KnowledgeSearchResult? knowledge)
    {
        if (knowledge is null || (knowledge.Hits.Count == 0 && knowledge.Entities.Count == 0))
        {
            return;
        }
        var lastUser = messages.FindLastIndex(m => m.Role == ChatRole.User && !m.Text.StartsWith("[otomo]", StringComparison.Ordinal));
        if (lastUser < 0)
        {
            return;
        }
        messages.Insert(lastUser, new ChatMessage(ChatRole.User, KnowledgeCitations.ToContextMessage(knowledge)));
    }

    private static void AppendPlan(List<ChatMessage> messages, PlanDoc? plan)
    {
        if (plan is null || plan.Items.Count == 0)
        {
            return;
        }
        var lastUser = messages.FindLastIndex(m => m.Role == ChatRole.User);
        if (lastUser < 0)
        {
            return;
        }
        var lines = plan.Items.Select(i => i.Status switch
        {
            PlanItemStatus.Done => "- [x] " + i.Text,
            PlanItemStatus.InProgress => "- [~] " + i.Text + " (in progress)",
            _ => "- [ ] " + i.Text,
        });
        var message = messages[lastUser];
        var contents = message.Contents.ToList();
        contents.Add(new TextContent("\n\n[Current plan]\n" + string.Join('\n', lines)));
        messages[lastUser] = new ChatMessage(ChatRole.User, contents);
    }
}
