using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.OpenUi;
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
            "ui": {
              "type": "string", "minLength": 1, "maxLength": 65536,
              "description": "An OpenUI program (see Interactive UI) shown under the question, e.g. a form; its @ToAssistant answers the question and the tool returns its label, message, form state and context. Not with options, multiSelect or schema; free text only with allowFreeText: true."
            },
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

    /// <summary>
    /// The schema the model sees: <c>ui</c> only for runs whose context has the "Interactive UI" section (spec 27 §5.5).
    /// Arguments are still checked against the full schema.
    /// </summary>
    public JsonElement DeclarationSchema(bool ui) => ui ? Descriptor.InputSchema : _plainSchema.Value;

    private readonly Lazy<JsonElement> _plainSchema;

    public AskUserTool() => _plainSchema = new(() =>
    {
        var schema = JsonNode.Parse(Descriptor.InputSchema.GetRawText())!.AsObject();
        schema["properties"]!.AsObject().Remove("ui");
        return JsonSerializer.SerializeToElement(schema);
    });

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
        catch (OtomoException ex) when (ex.ErrorCode == UiInvalid)
        {
            return ToolSleep.Finished(ToolResult.Error(ex.ErrorCode, ex.Message));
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
        var given = answer.Response.Deserialize<QuestionResponse>(OtomoJson.Options) ?? new();
        // An answer from the question's UI is returned as it came (spec 27 §5.5).
        return given.Ui is { } ui
            ? ToolResult.Json(JsonSerializer.SerializeToNode(ui, OtomoJson.Options)!.AsObject())
            : ToolResult.Json(Render(given, timedOut: false));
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

    public const string UiInvalid = "ui_invalid";

    /// <summary>
    /// The question from the arguments; <see cref="ArgumentException"/> explains what is unusable, an
    /// <see cref="OtomoException"/> with <see cref="UiInvalid"/> what is wrong with its UI.
    /// </summary>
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
        var ui = args.TryGetProperty("ui", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        var multi = args.TryGetProperty("multiSelect", out var m) && m.ValueKind == JsonValueKind.True;
        if (ui is not null)
        {
            if (options.Length > 0 || schema is not null || multi)
            {
                throw new ArgumentException("A question has a ui or options and a schema, not both.");
            }
            var validation = new OpenUiValidator().Validate(ui, OpenUiContext.Question);
            if (!validation.IsValid)
            {
                throw new OtomoException(UiInvalid,
                    "The question's UI is not valid; nothing was asked.\n" + OpenUiFeedback.Format(validation.Errors.Select(e => (0, e))));
            }
        }
        // A question with a UI takes free text only when asked for it; others default to allowing it.
        var allowFreeText = args.TryGetProperty("allowFreeText", out var f)
            ? f.ValueKind != JsonValueKind.False
            : ui is null;
        var question = new QuestionPayload
        {
            Prompt = args.GetProperty("question").GetString() ?? "",
            Options = options.Length > 0 ? options : null,
            MultiSelect = multi,
            AllowFreeText = allowFreeText || (options.Length == 0 && schema is null && ui is null),
            Ui = ui is null ? null : new QuestionUi(ui, OpenUiLibrarySpec.Otomo.Version),
            Schema = schema,
            TimeoutMinutes = args.TryGetProperty("timeoutMinutes", out var t) && t.ValueKind == JsonValueKind.Number
                ? Math.Clamp(t.GetInt32(), 1, MaxTimeoutMinutes)
                : null,
            DefaultResponse = args.TryGetProperty("defaultResponse", out var d) && d.ValueKind == JsonValueKind.Object
                ? d.Deserialize<QuestionResponse>(OtomoJson.Options)
                : null,
            Source = QuestionSources.AskUser,
        };
        if (question is { Ui: not null, DefaultResponse: { } uiDefault })
        {
            // The agent's own fallback on timeout: text only, since there is no click to stand for.
            if (uiDefault.SelectedOptionIds is { Length: > 0 } || uiDefault.FormValues is not null || string.IsNullOrWhiteSpace(uiDefault.Text))
            {
                throw new ArgumentException("The default response of a question with a ui is text.");
            }
        }
        else if (question.DefaultResponse is { } fallback)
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
