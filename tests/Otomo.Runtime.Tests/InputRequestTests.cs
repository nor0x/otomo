using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>HL-03: input requests wake the task that sleeps on them; answers are validated and delivered once.</summary>
public sealed class InputRequestTests
{
    /// <summary>A sleeping tool that asks a question and returns the answer.</summary>
    private sealed class AskTool(object payload, InputRequestKind kind = InputRequestKind.Question) : ISleepingTool
    {
        public ToolDescriptor Descriptor { get; } = new("ask", "Asks.", JsonElement.Parse("""{ "type": "object" }"""), ToolSource.Builtin, ToolRisk.ReadOnly, ToolReplay.Safe, ToolNeeds.None);

        public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct)
        {
            var service = invocation.Host.Services.GetRequiredService<IInputRequestService>();
            var id = service.Create(invocation.Host.Tx, new InputRequestDraft(
                invocation.AgentId, "Helper", invocation.ThreadId, invocation.RunId, invocation.ToolCallId, kind, payload, null, invocation.Host.TaskId));
            return ValueTask.FromResult(new ToolSleep(null, [new SignalWait(InputSignals.Answer.Name, id.ToString())], JsonSerializer.SerializeToElement(id)));
        }

        public ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct)
        {
            var id = wake.Data!.Value.GetGuid();
            var answer = InputRequestCommits.FindAnswer(wake.Signals, id)!;
            return ValueTask.FromResult(answer.AnsweredBy == InputAnsweredBy.Cancelled
                ? ToolResult.Text("The user dismissed the request.")
                : ToolResult.Text("answer: " + answer.Response.GetRawText()));
        }
    }

    private static readonly QuestionPayload Question = new()
    {
        Prompt = "Which color?",
        Options = [new QuestionOption("red", "Red"), new QuestionOption("blue", "Blue")],
        AllowFreeText = false,
    };

    private static Task<(RuntimeFixture F, Guid Thread, Guid Run, InputRequest Request)> AskAsync(QuestionPayload? question = null) =>
        AskAsync(new AskTool(question ?? Question));

    private static async Task<(RuntimeFixture F, Guid Thread, Guid Run, InputRequest Request)> AskAsync(AskTool tool)
    {
        var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(tool)));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("ask", new { })), Turns.Text("thanks"));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "go")).TaskId!.Value;
        await RuntimeFixture.WaitUntilAsync(() => !f.Store.InputRequests.IsEmpty, "the input request");
        return (f, thread, run, f.Store.InputRequests.Values.Single());
    }

    private static IInputRequestService Service(RuntimeFixture f) =>
        f.Services.CreateScope().ServiceProvider.GetRequiredService<IInputRequestService>();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, OtomoJson.Options);

    [Fact]
    public async Task An_answer_wakes_the_sleeping_tool_and_a_second_answer_is_a_conflict()
    {
        var (f, thread, run, request) = await AskAsync();
        await using var _ = f;
        request.Kind.ShouldBe(InputRequestKind.Question);
        request.DurableTaskId.ShouldNotBeNull();
        (await f.EntriesAsync(thread)).OfType(EntryTypes.InputRequest).ShouldHaveSingleItem();
        (await f.EventsAsync()).ShouldContain(e => e.Type == InputEvents.Created);
        f.Projected<NotificationRequested>().ShouldContain(n => n.Kind == NotificationKind.InputRequested && n.Title == "Helper asks a question");

        var userId = Guid.CreateVersion7();
        var result = await Service(f).AnswerAsync(request.Id, Json(new { selectedOptionIds = new[] { "blue" } }), userId, RuntimeFixture.Ct);
        result.Request.Status.ShouldBe(InputRequestStatus.Answered);
        result.Request.AnsweredByUserId.ShouldBe(userId);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        entries.OfType(EntryTypes.InputResponse).Single().Payload<InputResponsePayload>().InputRequestId.ShouldBe(request.Id);
        entries.OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>().Content.Single().Text!.ShouldContain("blue");
        (await f.EventsAsync()).ShouldContain(e => e.Type == InputEvents.Resolved);

        var again = await Should.ThrowAsync<OtomoException>(() => Service(f).AnswerAsync(request.Id, Json(new { selectedOptionIds = new[] { "red" } }), userId, RuntimeFixture.Ct));
        again.ErrorCode.ShouldBe("not_pending");
        again.StatusCode.ShouldBe(409);
    }

    [Fact]
    public async Task Concurrent_answers_deliver_exactly_one()
    {
        var (f, thread, run, request) = await AskAsync();
        await using var _ = f;

        var attempts = Enumerable.Range(0, 5).Select(i => Task.Run(async () =>
        {
            try
            {
                await Service(f).AnswerAsync(request.Id, Json(new { selectedOptionIds = new[] { i % 2 == 0 ? "red" : "blue" } }), Guid.CreateVersion7(), RuntimeFixture.Ct);
                return true;
            }
            catch (OtomoException ex) when (ex.ErrorCode == "not_pending")
            {
                return false;
            }
        })).ToList();
        (await Task.WhenAll(attempts)).Count(won => won).ShouldBe(1);
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.InputResponse).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_cancelled_request_tells_the_tool_it_was_dismissed()
    {
        var (f, thread, run, request) = await AskAsync();
        await using var _ = f;

        (await Service(f).CancelAsync(request.Id, Guid.CreateVersion7(), RuntimeFixture.Ct)).Request.Status.ShouldBe(InputRequestStatus.Cancelled);
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>().Content.Single().Text.ShouldBe("The user dismissed the request.");
    }

    [Fact]
    public async Task Answers_that_do_not_fit_the_question_are_rejected()
    {
        var (f, _, _, request) = await AskAsync();
        await using var __ = f;

        foreach (var response in new object[] { new { }, new { selectedOptionIds = new[] { "green" } }, new { selectedOptionIds = new[] { "red", "blue" } }, new { text = "purple" } })
        {
            var ex = await Should.ThrowAsync<OtomoException>(() => Service(f).AnswerAsync(request.Id, Json(response), Guid.CreateVersion7(), RuntimeFixture.Ct));
            ex.ErrorCode.ShouldBe("invalid_response");
        }
        var missing = await Should.ThrowAsync<OtomoException>(() => Service(f).AnswerAsync(Guid.CreateVersion7(), Json(new { text = "x" }), Guid.CreateVersion7(), RuntimeFixture.Ct));
        missing.StatusCode.ShouldBe(404);
    }

    [Fact]
    public async Task Secret_requests_are_never_answered_through_the_generic_answer()
    {
        var (f, _, _, request) = await AskAsync(new AskTool(new SecretPayload { Name = "GITHUB_TOKEN", Reason = "push", TtlMinutes = 60 }, InputRequestKind.Secret));
        await using var __ = f;

        request.Kind.ShouldBe(InputRequestKind.Secret);
        var ex = await Should.ThrowAsync<OtomoException>(() => Service(f).AnswerAsync(request.Id, Json(new { provided = true, value = "ghp_x" }), Guid.CreateVersion7(), RuntimeFixture.Ct));
        ex.ErrorCode.ShouldBe("use_secret_endpoint");
        f.Store.InputRequests[request.Id].Status.ShouldBe(InputRequestStatus.Pending);
        InputRequestService.Validate(InputRequestKind.Secret, request.Payload, Json(new { provided = true })).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("""{ "decision": "approve" }""", null)]
    [InlineData("""{ "decision": "reject", "note": "no" }""", null)]
    [InlineData("""{ }""", "decision")]
    [InlineData("""{ "remember": "always" }""", "decision")]
    [InlineData("""{ "decision": "reject", "remember": "thread" }""", "remembered")]
    public void Approval_responses_need_an_explicit_decision(string response, string? problem)
    {
        var result = InputRequestService.Validate(InputRequestKind.Approval, Json(new { }), JsonElement.Parse(response));
        if (problem is null)
        {
            result.ShouldBeNull();
        }
        else
        {
            result.ShouldNotBeNull().ShouldContain(problem);
        }
    }

    [Fact]
    public void Form_answers_are_validated_against_the_schema()
    {
        var question = Json(new QuestionPayload
        {
            Prompt = "Details",
            Schema = JsonElement.Parse("""{ "type": "object", "properties": { "age": { "type": "integer", "minimum": 0 } }, "required": ["age"] }"""),
        });
        InputRequestService.Validate(InputRequestKind.Question, question, JsonElement.Parse("""{ "formValues": { "age": 3 } }""")).ShouldBeNull();
        InputRequestService.Validate(InputRequestKind.Question, question, JsonElement.Parse("""{ "formValues": { "age": -1 } }""")).ShouldNotBeNull();
        InputRequestService.Validate(InputRequestKind.Question, question, JsonElement.Parse("""{ "formValues": { } }""")).ShouldNotBeNull();
    }
}
