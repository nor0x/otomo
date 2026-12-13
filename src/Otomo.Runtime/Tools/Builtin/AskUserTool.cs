using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Inputs;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>
/// <c>ask_user</c> (spec 15 §5.1): creates a Question request and sleeps on <c>input.answer</c> (and the timeout, if any),
/// then returns the answer as JSON (<c>{ "selected": [...], "text": ..., "values": ... }</c>), the default response or
/// <c>{ "timedOut": true }</c>.
/// </summary>
public sealed class AskUserTool : ISleepingTool
{
    public const int MaxTimeoutMinutes = 10_080;

    public ToolDescriptor Descriptor { get; } = new(
        BuiltinTools.AskUser,
        "Ask the user a question and wait for the answer. Use it when you need a decision or information only the user has. " +
        "Offer options when the answer is one of a few choices; use a JSON Schema form (\"schema\") for structured details. " +
        "Ask one clear question at a time.",
        BuiltinTools.Schema("""
        {
          "type": "object",
          "properties": {
            "question": { "type": "string", "minLength": 1, "maxLength": 4000, "description": "Markdown." },
            "options": {
              "type": "array",
              "maxItems": 20,
              "items": {
                "type": "object",
                "properties": {
                  "id": { "type": "string", "minLength": 1, "maxLength": 100 },
                  "label": { "type": "string", "minLength": 1, "maxLength": 200 },
                  "description": { "type": "string", "maxLength": 500 }
                },
                "required": ["id", "label"],
                "additionalProperties": false
              }
            },
            "allowFreeText": { "type": "boolean", "description": "Default true." },
            "multiSelect": { "type": "boolean" },
            "schema": { "type": ["object", "null"], "description": "A JSON Schema of type object: the answer is a form." },
            "timeoutMinutes": { "type": ["integer", "null"], "minimum": 1, "maximum": 10080 },
            "defaultResponse": {
              "type": ["object", "null"],
              "description": "Used when the question times out.",
              "properties": {
                "selectedOptionIds": { "type": "array", "items": { "type": "string" } },
                "text": { "type": "string" }
              },
              "additionalProperties": false
            }
          },
          "required": ["question"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None);

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        throw new InvalidOperationException("ask_user is a sleeping tool; the tool task calls BeginAsync and ResumeAsync.");

    public async ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var args = invocation.Arguments;
        QuestionPayload question;
        try
        {
            question = Parse(args);
        }
        catch (ArgumentException ex)
        {
            return ToolSleep.Finished(ToolResult.Error("invalid_arguments", ex.Message));
        }
        var host = invocation.Host;
        var now = host.Time.GetUtcNow();
        var until = question.TimeoutMinutes is { } minutes ? now.AddMinutes(minutes) : (DateTimeOffset?)null;
        var agent = await host.Services.GetRequiredService<IRuntimeStore>().GetAgentAsync(invocation.AgentId, ct);
        var id = host.Services.GetRequiredService<IInputRequestService>().Create(host.Tx, new InputRequestDraft(
            invocation.AgentId, agent?.Name ?? "The agent", invocation.ThreadId, invocation.RunId, invocation.ToolCallId,
            InputRequestKind.Question, question, until, host.TaskId));
        var data = JsonSerializer.SerializeToElement(new AskState(id, until, question.DefaultResponse), OtomoJson.Options);
        return new ToolSleep(until, [new SignalWait(InputSignals.Answer.Name, id.ToString())], data, id);
    }

    public async ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(wake);
        var state = wake.Data?.Deserialize<AskState>(OtomoJson.Options) ?? throw new InvalidOperationException("ask_user woke without its state.");
        var host = invocation.Host;
        var storage = host.Services.GetRequiredService<IDurableStorage>();
        var answer = await InputRequestCommits.FindAnswerAsync(wake.Signals, storage, host.TaskId, state.RequestId, ct);
        if (answer is null)
        {
            var now = host.Time.GetUtcNow();
            if (state.Until is not { } until || now < until)
            {
                return ToolResult.Error("no_answer", "The question ended without an answer.");
            }
            // Timed out. The resolution guard makes this commit fail if an answer won the race; the rerun then finds it.
            JsonElement response = state.Default is { } fallback
                ? JsonSerializer.SerializeToElement(fallback, OtomoJson.Options)
                : JsonSerializer.SerializeToElement(new { timedOut = true });
            InputRequestCommits.Resolve(host.Tx, new InputRequestRef(state.RequestId, invocation.AgentId, invocation.ThreadId, invocation.RunId),
                InputRequestStatus.Expired, new InputAnswer(response, InputAnsweredBy.Timeout, null), now);
            return state.Default is { } d
                ? ToolResult.Json(Render(d, timedOut: true))
                : ToolResult.Json(new JsonObject { ["timedOut"] = true });
        }
        if (answer.AnsweredBy == InputAnsweredBy.Cancelled)
        {
            return ToolResult.Text(InputRequestCommits.DismissedMessage);
        }
        return ToolResult.Json(Render(answer.Response.Deserialize<QuestionResponse>(OtomoJson.Options) ?? new(), timedOut: false));
    }

    /// <summary>The answer as the model sees it.</summary>
    private static JsonObject Render(QuestionResponse response, bool timedOut)
    {
        var result = new JsonObject
        {
            ["selected"] = new JsonArray([.. (response.SelectedOptionIds ?? []).Select(id => (JsonNode?)JsonValue.Create(id))]),
            ["text"] = response.Text,
        };
        if (response.FormValues is { } values)
        {
            result["values"] = JsonSerializer.SerializeToNode(values, OtomoJson.Options);
        }
        if (timedOut)
        {
            result["timedOut"] = true;
            result["default"] = true;
        }
        return result;
    }

    /// <summary>The question from the arguments; <see cref="ArgumentException"/> explains what is unusable.</summary>
    public static QuestionPayload Parse(JsonElement args)
    {
        var options = args.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.Deserialize<QuestionOption[]>(OtomoJson.Options) ?? []
            : [];
        if (options.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != options.Length)
        {
            throw new ArgumentException("Option IDs must be unique.");
        }
        JsonElement? schema = args.TryGetProperty("schema", out var sc) && sc.ValueKind == JsonValueKind.Object ? sc.Clone() : null;
        if (schema is { } form)
        {
            if (!form.TryGetProperty("type", out var type) || type.GetString() != "object" || !form.TryGetProperty("properties", out _))
            {
                throw new ArgumentException("The schema must be a JSON Schema of type object with properties.");
            }
            try
            {
                _ = JsonSchema.FromText(form.GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or JsonSchemaException or ArgumentException)
            {
                throw new ArgumentException("The schema is not a valid JSON Schema: " + ex.Message);
            }
        }
        var allowFreeText = !args.TryGetProperty("allowFreeText", out var f) || f.ValueKind != JsonValueKind.False;
        var question = new QuestionPayload
        {
            Prompt = args.GetProperty("question").GetString() ?? "",
            Options = options.Length > 0 ? options : null,
            MultiSelect = args.TryGetProperty("multiSelect", out var m) && m.ValueKind == JsonValueKind.True,
            AllowFreeText = allowFreeText || (options.Length == 0 && schema is null),
            Schema = schema,
            TimeoutMinutes = args.TryGetProperty("timeoutMinutes", out var t) && t.ValueKind == JsonValueKind.Number
                ? Math.Clamp(t.GetInt32(), 1, MaxTimeoutMinutes)
                : null,
            DefaultResponse = args.TryGetProperty("defaultResponse", out var d) && d.ValueKind == JsonValueKind.Object
                ? d.Deserialize<QuestionResponse>(OtomoJson.Options)
                : null,
            Source = QuestionSources.AskUser,
        };
        if (question.DefaultResponse is { } fallback)
        {
            var payload = JsonSerializer.SerializeToElement(question, OtomoJson.Options);
            if (InputRequestService.Validate(InputRequestKind.Question, payload, JsonSerializer.SerializeToElement(fallback, OtomoJson.Options)) is { } problem)
            {
                throw new ArgumentException("The default response does not fit the question: " + problem);
            }
        }
        return question;
    }

    private sealed record AskState(Guid RequestId, DateTimeOffset? Until, QuestionResponse? Default);
}
