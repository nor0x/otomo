using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Providers.Fake;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>What a scripted agent sees when it is asked for its next turn.</summary>
internal sealed record AgentTurnContext(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    /// <summary>The text of the newest tool result the model was given, without the <c>tool_output</c> wrapper.</summary>
    public string LastToolResult
    {
        get
        {
            var text = Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault()?.Result switch
            {
                null => "",
                string s => s,
                var other => other.ToString() ?? "",
            };
            if (text.StartsWith("<tool_output", StringComparison.Ordinal))
            {
                var start = text.IndexOf('\n', StringComparison.Ordinal) + 1;
                var end = text.LastIndexOf("\n</tool_output>", StringComparison.Ordinal);
                text = end > start ? text[start..end] : text;
            }
            return text;
        }
    }

    public IReadOnlyList<string> ToolNames => [.. Options?.Tools?.Select(t => t.Name) ?? []];

    public string ToolDescription(string name) => Options?.Tools?.FirstOrDefault(t => t.Name == name)?.Description ?? "";
}

/// <summary>
/// Scripts several agents on the one scripted model (spec 17 tests): every agent created with
/// <see cref="CreateAgentAsync"/> gets a marker in its instructions, and its turns come from its own queue.
/// An agent whose queue is empty answers "(done)".
/// </summary>
internal sealed class AgentScripts
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Func<AgentTurnContext, ScriptedTurn>>> _queues = new(StringComparer.Ordinal);

    public AgentScripts(ScriptedModels models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models.For(RuntimeTestApp.ModelId).Responder = Respond;
    }

    /// <summary>Every model call, by agent marker.</summary>
    public ConcurrentDictionary<string, ConcurrentBag<AgentTurnContext>> Calls { get; } = new(StringComparer.Ordinal);

    public static string Marker(string key) => $"[[agent:{key}]]";

    public AgentScripts Script(string key, params ScriptedTurn[] turns)
    {
        foreach (var turn in turns)
        {
            Then(key, _ => turn);
        }
        return this;
    }

    public AgentScripts Then(string key, Func<AgentTurnContext, ScriptedTurn> turn)
    {
        _queues.GetOrAdd(key, _ => new()).Enqueue(turn);
        return this;
    }

    private ScriptedTurn? Respond(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var system = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? "";
        var start = system.IndexOf("[[agent:", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        var end = system.IndexOf("]]", start, StringComparison.Ordinal);
        var key = system[(start + "[[agent:".Length)..end];
        var context = new AgentTurnContext(messages, options);
        Calls.GetOrAdd(key, _ => []).Add(context);
        return _queues.TryGetValue(key, out var queue) && queue.TryDequeue(out var next) ? next(context) : Turns.Text("(done)");
    }

    /// <summary>Creates an agent on the scripted model with this script key (approval mode Never unless set).</summary>
    public static async Task<AgentDto> CreateAgentAsync(HttpClient client, string key, string name, AgentConfig? config = null, string? description = null, bool approvals = false)
    {
        config ??= new AgentConfig();
        config = config with
        {
            Instructions = Marker(key) + "\n" + config.Instructions,
            Model = config.Model with { Primary = new ModelRef(RuntimeTestApp.ConnectionId, RuntimeTestApp.ModelId) },
            Approval = approvals ? config.Approval : config.Approval with { Mode = ApprovalMode.Never },
        };
        var response = await client.PostAsJsonAsync("/api/agents", new { name, description = description ?? $"{name} does {key} work.", config }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!;
    }

    /// <summary>The tool results of a thread, in order: their status and their text (JSON content as JSON text).</summary>
    public static async Task<IReadOnlyList<(string Status, string Text)>> ToolResultsAsync(HttpClient client, Guid threadId)
    {
        var entries = await RuntimeTestApp.EntriesAsync(client, threadId);
        return [.. entries.Items.Where(e => e.Type == EntryTypes.ToolResult).Select(e => (e.Payload.GetProperty("status").GetString() ?? "", Text(e.Payload)))];
    }

    private static string Text(JsonElement payload) => string.Concat(payload.GetProperty("content").EnumerateArray().Select(c =>
        c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()
        : c.TryGetProperty("json", out var j) ? j.GetRawText() : ""));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
