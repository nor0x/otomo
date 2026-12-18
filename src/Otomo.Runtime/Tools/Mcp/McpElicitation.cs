using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Inputs;
using Otomo.Runtime.Inputs;

namespace Otomo.Runtime.Tools.Mcp;

/// <summary>
/// Elicitation → input request (spec 13 §6.4, MC-08): the server's message and requested schema become a question in the
/// calling run's thread; the tool call blocks until the user answers (accept, with the form values), dismisses it
/// (cancel) or 30 minutes pass (decline). The server's message is untrusted text shown to the user; the answer goes only to
/// that server.
/// </summary>
public sealed class McpElicitation(InProcessInputs inputs, IRuntimeStore store) : IMcpElicitation
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    public async ValueTask<ElicitResult> ElicitAsync(ToolInvocation invocation, string serverName, ElicitRequestParams request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestedSchema is null)
        {
            // URL-mode elicitation (open a page) is not supported in v1.
            return new ElicitResult { Action = "decline" };
        }
        var schema = JsonSerializer.SerializeToElement(request.RequestedSchema, McpJsonUtilities.DefaultOptions);
        var hasFields = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object && properties.EnumerateObject().Any();
        var question = new QuestionPayload
        {
            Prompt = $"The MCP server **{serverName}** asks:\n\n{request.Message}",
            Schema = hasFields ? schema : null,
            AllowFreeText = !hasFields,
            Source = QuestionSources.McpElicitation,
            TimeoutMinutes = (int)Timeout.TotalMinutes,
        };
        var agent = await store.GetAgentAsync(invocation.AgentId, ct);
        var draft = new InputRequestDraft(invocation.AgentId, agent?.Name ?? "The agent", invocation.ThreadId, invocation.RunId, invocation.ToolCallId,
            InputRequestKind.Question, question, null, null);
        var answer = await inputs.AskAsync(draft, Timeout, ct);
        if (answer is null)
        {
            return new ElicitResult { Action = "decline" };
        }
        if (answer.AnsweredBy != InputAnsweredBy.User)
        {
            return new ElicitResult { Action = "cancel" };
        }
        var response = answer.Response.Deserialize<QuestionResponse>(OtomoJson.Options);
        var content = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (response?.FormValues is { } values)
        {
            foreach (var (key, value) in values)
            {
                content[key] = value.Clone();
            }
        }
        else if (!string.IsNullOrEmpty(response?.Text) && hasFields && properties.EnumerateObject().Count() == 1)
        {
            content[properties.EnumerateObject().First().Name] = JsonSerializer.SerializeToElement(response.Text);
        }
        return new ElicitResult { Action = "accept", Content = content };
    }
}
