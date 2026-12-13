using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Inputs;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>HL-05: <c>ask_user</c> asks, sleeps, and returns the answer, the default or a timeout.</summary>
public sealed class AskUserToolTests
{
    private static async Task<(RuntimeFixture F, Guid Thread, Guid Run, InputRequest? Request)> AskAsync(object args, bool waitForRequest = true)
    {
        var f = new RuntimeFixture();
        var agent = f.CreateAgent(new AgentConfig { Approval = new ApprovalPolicy { Mode = ApprovalMode.Ask } });
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("ask_user", args)), Turns.Text("thanks"));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "help me")).TaskId!.Value;
        if (!waitForRequest)
        {
            return (f, thread, run, null);
        }
        await RuntimeFixture.WaitUntilAsync(() => !f.Store.InputRequests.IsEmpty, "the question");
        return (f, thread, run, f.Store.InputRequests.Values.Single());
    }

    private static Task<AnswerResult> AnswerAsync(RuntimeFixture f, Guid id, object response) =>
        f.Services.CreateScope().ServiceProvider.GetRequiredService<IInputRequestService>()
            .AnswerAsync(id, JsonSerializer.SerializeToElement(response, OtomoJson.Options), Guid.CreateVersion7(), RuntimeFixture.Ct);

    private static async Task<JsonElement> ResultAsync(RuntimeFixture f, Guid thread, Guid run)
    {
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var result = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>();
        result.Status.ShouldBe(ToolResultStatus.Ok, result.Content.Single().Text);
        return result.Content.Single().Json!.Value;
    }

    [Fact]
    public async Task A_multi_option_question_returns_the_selected_options()
    {
        var (f, thread, run, request) = await AskAsync(new
        {
            question = "Which regions?",
            options = new[] { new { id = "eu", label = "Europe" }, new { id = "us", label = "United States" }, new { id = "asia", label = "Asia" } },
            multiSelect = true,
            allowFreeText = false,
        });
        await using var _ = f;
        var payload = request!.Payload.Deserialize<QuestionPayload>(OtomoJson.Options)!;
        payload.Prompt.ShouldBe("Which regions?");
        payload.Options!.Select(o => o.Id).ShouldBe(["eu", "us", "asia"]);
        payload.MultiSelect.ShouldBeTrue();
        payload.AllowFreeText.ShouldBeFalse();
        payload.Source.ShouldBe(QuestionSources.AskUser);
        request.ExpiresAt.ShouldBeNull();

        await AnswerAsync(f, request.Id, new { selectedOptionIds = new[] { "eu", "asia" } });

        var result = await ResultAsync(f, thread, run);
        result.GetProperty("selected").EnumerateArray().Select(e => e.GetString()).ShouldBe(["eu", "asia"]);
        result.GetProperty("text").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_free_text_question_returns_the_text()
    {
        var (f, thread, run, request) = await AskAsync(new { question = "What is the deadline?" });
        await using var _ = f;

        await AnswerAsync(f, request!.Id, new { text = "Friday" });

        (await ResultAsync(f, thread, run)).GetProperty("text").GetString().ShouldBe("Friday");
    }

    [Fact]
    public async Task A_form_question_returns_the_values()
    {
        var (f, thread, run, request) = await AskAsync(new
        {
            question = "Trip details",
            schema = new
            {
                type = "object",
                properties = new { city = new { type = "string" }, nights = new { type = "integer", minimum = 1 } },
                required = new[] { "city", "nights" },
            },
        });
        await using var _ = f;
        await Should.ThrowAsync<OtomoException>(() => AnswerAsync(f, request!.Id, new { formValues = new { city = "Graz", nights = 0 } }));

        await AnswerAsync(f, request!.Id, new { formValues = new { city = "Graz", nights = 2 } });

        var values = (await ResultAsync(f, thread, run)).GetProperty("values");
        values.GetProperty("city").GetString().ShouldBe("Graz");
        values.GetProperty("nights").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task A_timed_out_question_returns_the_default_response()
    {
        var (f, thread, run, request) = await AskAsync(new
        {
            question = "Proceed with EU?",
            options = new[] { new { id = "yes", label = "Yes" }, new { id = "no", label = "No" } },
            timeoutMinutes = 10,
            defaultResponse = new { selectedOptionIds = new[] { "yes" } },
        });
        await using var _ = f;
        request!.ExpiresAt.ShouldBe(f.Clock.GetUtcNow().AddMinutes(10));

        f.Clock.Advance(TimeSpan.FromMinutes(11));

        var result = await ResultAsync(f, thread, run);
        result.GetProperty("selected").EnumerateArray().Single().GetString().ShouldBe("yes");
        result.GetProperty("timedOut").GetBoolean().ShouldBeTrue();
        var row = f.Store.InputRequests[request.Id];
        row.Status.ShouldBe(InputRequestStatus.Expired);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.InputResponse).Single().Payload<InputResponsePayload>().AnsweredBy.ShouldBe(InputAnsweredBy.Timeout);
        (await Should.ThrowAsync<OtomoException>(() => AnswerAsync(f, request.Id, new { selectedOptionIds = new[] { "no" } }))).ErrorCode.ShouldBe("not_pending");
    }

    [Fact]
    public async Task A_timed_out_question_without_a_default_says_so()
    {
        var (f, thread, run, _) = await AskAsync(new { question = "Anything else?", timeoutMinutes = 1 });
        await using var __ = f;

        f.Clock.Advance(TimeSpan.FromMinutes(2));

        (await ResultAsync(f, thread, run)).GetProperty("timedOut").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Unusable_arguments_are_an_error_without_a_request()
    {
        var (f, thread, run, _) = await AskAsync(new
        {
            question = "Pick",
            options = new[] { new { id = "a", label = "A" }, new { id = "a", label = "Also A" } },
        }, waitForRequest: false);
        await using var __ = f;

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var result = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>();
        result.Status.ShouldBe(ToolResultStatus.Error);
        result.Content.Single().Text!.ShouldContain("unique");
        f.Store.InputRequests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{ "question": "q", "schema": { "type": "string" } }""", "type object")]
    [InlineData("""{ "question": "q", "options": [{ "id": "a", "label": "A" }], "defaultResponse": { "selectedOptionIds": ["b"] } }""", "default response")]
    public void Parse_rejects_unusable_questions(string args, string problem) =>
        Should.Throw<ArgumentException>(() => Otomo.Runtime.Tools.Builtin.AskUserTool.Parse(JsonElement.Parse(args))).Message.ShouldContain(problem);
}
