using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.PublishArtifactToolTests;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OU-09: <c>ask_user</c> with a UI: the argument, its checks, UI answers and the result the agent gets.</summary>
public sealed class QuestionUiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Form = "root = Form(\"dest\", send, [email])\nemail = FormControl(\"Email\", Input(\"email\", \"you@example.com\", \"email\", {required: true}))\nsend = Button(\"Send\", @ToAssistant(\"Send it\", {report: 7}))";

    private static readonly AgentConfig InlineUi = new() { Ui = new UiSettings { Inline = true } };

    private static async Task<InputRequestDto> PendingAsync(HttpClient client, Guid threadId)
    {
        InputRequestDto? found = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={threadId}", OtomoJson.Options, Ct))!;
            found = page.Items.Count > 0 ? page.Items[0] : null;
            return found is not null;
        }, "a pending question");
        return found!;
    }

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient client, Guid id, object response) =>
        client.PostAsJsonAsync($"/api/input-requests/{id}/answer", new { response }, OtomoJson.Options, Ct);

    private static JsonElement Declared(Otomo.TestKit.FakeChatRequest request) =>
        request.Options!.Tools!.OfType<AIFunctionDeclaration>().Single(t => t.Name == "ask_user").JsonSchema.GetProperty("properties");

    [Fact]
    public async Task A_form_answers_the_question_and_the_agent_gets_its_values()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Where should I send the report?", ui = Form }), Turns.Text("Sent."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, InlineUi);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Send the report")).RunId;

        var pending = await PendingAsync(client, thread.Id);
        var ui = pending.Payload.GetProperty("ui");
        (ui.GetProperty("program").GetString(), ui.GetProperty("libraryVersion").GetInt32()).ShouldBe((Form, 1));
        pending.Payload.GetProperty("allowFreeText").GetBoolean().ShouldBeFalse();
        Declared(models.For(ModelId).Requests[0]).TryGetProperty("ui", out _).ShouldBeTrue();

        // Only the UI answers it.
        foreach (var other in new object[] { new { text = "me@example.com" }, new { selectedOptionIds = new[] { "a" } } })
        {
            var refused = await AnswerAsync(client, pending.Id, other);
            await refused.ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_answer_invalid");
        }
        await (await AnswerAsync(client, pending.Id, new { ui = new { label = "", message = "x" } }))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_answer_invalid");

        var answer = new
        {
            ui = new
            {
                label = "Send",
                message = "Send it",
                formName = "dest",
                formState = new { email = new { value = "ada@example.com" } },
                context = new { report = 7 },
            },
        };
        var answered = await AnswerAsync(client, pending.Id, answer);
        answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync(Ct));
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var result = (await ResultsAsync(client, thread.Id)).Single();
        result.Status.ShouldBe("Ok");
        var json = result.Json!.Value;
        json.GetProperty("label").GetString().ShouldBe("Send");
        json.GetProperty("message").GetString().ShouldBe("Send it");
        json.GetProperty("formState").GetProperty("email").GetProperty("value").GetString().ShouldBe("ada@example.com");
        json.GetProperty("context").GetProperty("report").GetInt32().ShouldBe(7);
        var seen = models.For(ModelId).Requests[1].Messages.Last(m => m.Role == ChatRole.Tool)
            .Contents.OfType<FunctionResultContent>().Single().Result?.ToString();
        seen.ShouldNotBeNull().ShouldContain("ada@example.com");
    }

    [Fact]
    public async Task An_invalid_ui_fails_the_tool_and_asks_nothing()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("ask_user", new { question = "Pick", ui = "root = Stack([x])\nx = Chartt(\"a\")" }),
            Turns.Tool("ask_user", new { question = "Pick", ui = Form, options = new[] { new { id = "a", label = "A" } } }),
            Turns.Tool("ask_user", new { question = "Pick", ui = "root = Stack([t])\nd = Query(\"file\", {path: \"data/a.csv\"}, {rows: []})\nt = Table([Column(\"a\", \"A\")], d.rows)" }),
            Turns.Text("Gave up."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, InlineUi);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Ask me")).RunId, RunStatus.Completed);

        var results = await ResultsAsync(client, thread.Id);
        results.Select(r => r.Status).ShouldBe(["Error", "Error", "Error"]);
        results[0].Text.ShouldContain(AskUserTool.UiInvalid);
        results[0].Text.ShouldContain("Block 1: `unknown-component` `Chartt` in statement `x`.");
        results[1].Text.ShouldContain("not both");
        results[2].Text.ShouldContain("query-unavailable");
        var all = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?threadId={thread.Id}", OtomoJson.Options, Ct))!;
        all.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_the_ui_section_the_argument_is_not_offered_and_ui_answers_are_refused()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Which one?" }), Turns.Text("Ok."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Ask me")).RunId;

        var pending = await PendingAsync(client, thread.Id);
        Declared(models.For(ModelId).Requests[0]).TryGetProperty("ui", out _).ShouldBeFalse();
        await (await AnswerAsync(client, pending.Id, new { ui = new { label = "Go", message = "Go" } }))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_answer_invalid");
        (await AnswerAsync(client, pending.Id, new { text = "This one" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await WaitForRunAsync(client, runId, RunStatus.Completed);
    }

    [Fact]
    public async Task Free_text_answers_a_ui_question_when_the_agent_allows_it()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Where to?", ui = Form, allowFreeText = true }), Turns.Text("Ok."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, InlineUi);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Ask me")).RunId;

        var pending = await PendingAsync(client, thread.Id);
        (await AnswerAsync(client, pending.Id, new { text = "Just print it." })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await WaitForRunAsync(client, runId, RunStatus.Completed);
        (await ResultsAsync(client, thread.Id)).Single().Json!.Value.GetProperty("text").GetString().ShouldBe("Just print it.");
    }
}
