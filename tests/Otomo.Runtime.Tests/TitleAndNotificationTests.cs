using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-13: the title task and notifications at the end of runs.</summary>
public sealed class TitleAndNotificationTests
{
    [Fact]
    public async Task A_thread_gets_a_title_after_its_first_run_and_only_once()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent, title: "");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("Vienna has about two million people."), Turns.Text("\"Population of Vienna.\"\nextra line"));
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "How many people live in Vienna?")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ThreadTitleGenerated>().Any(), "the title");

        f.Projected<ThreadTitleGenerated>().Single().Title.ShouldBe("Population of Vienna");
        f.Store.Threads[thread].Title.ShouldBe("Population of Vienna");
        var titleCall = f.Models.Calls.Single(c => c.Context.Purpose == ModelPurpose.Title);
        titleCall.Model.ShouldBe(RuntimeFixture.Primary);
        var titleRequest = f.Models.For(RuntimeFixture.Primary).Requests[^1];
        titleRequest.Streaming.ShouldBeFalse();
        // Room for reasoning models, which spend output tokens before the title, and as little reasoning as they take (#59).
        titleRequest.Options!.MaxOutputTokens.ShouldBe(TitleTaskDefinition.MaxOutputTokens);
        titleRequest.Options.Reasoning.ShouldNotBeNull().Effort.ShouldBe(Microsoft.Extensions.AI.ReasoningEffort.Low);
        titleRequest.Texts().ShouldContain("How many people live in Vienna?");
        (await f.EventsAsync()).Where(e => e.Type == RuntimeEvents.ThreadUpdated)
            .Any(e => e.Data["title"]?.GetValue<string>() == "Population of Vienna").ShouldBeTrue();

        // A second run does not ask for a title again.
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("Graz: about 300,000."));
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "And Graz?")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        await Task.Delay(200, RuntimeFixture.Ct);
        f.Models.Calls.Count(c => c.Context.Purpose == ModelPurpose.Title).ShouldBe(1);
        f.Models.For(RuntimeFixture.Primary).Remaining.ShouldBe(0);
    }

    [Fact]
    public async Task The_workspace_default_model_writes_titles_and_a_failure_names_the_thread_after_its_first_message()
    {
        await using var f = new RuntimeFixture();
        var titleModel = new ModelRef(RuntimeFixture.ConnectionId, "title-model");
        f.Store.Workspace = new Otomo.Core.Entities.Workspace { Name = "W", Settings = new WorkspaceSettings { DefaultModel = titleModel } };
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent, title: "");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("answer"));
        f.Models.Script(titleModel, Turns.Error(Otomo.Providers.ModelCallErrorKind.Unavailable));
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "question")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        await RuntimeFixture.WaitUntilAsync(() => f.Models.Calls.Any(c => c.Context.Purpose == ModelPurpose.Title), "the title call");
        var titleTask = (await f.Harness.ListTasksAsync(new TaskQuery(ConversationId: thread), RuntimeFixture.Ct)).Single(t => t.Kind == "otomo.title");
        (await f.WaitForEndAsync(titleTask.Id)).Status.ShouldBe(DurableTaskStatus.Completed);

        f.Models.Calls.Single(c => c.Context.Purpose == ModelPurpose.Title).Model.ShouldBe(titleModel);
        f.Projected<ThreadTitleGenerated>().ShouldHaveSingleItem().Title.ShouldBe("question");
        f.Store.Threads[thread].Title.ShouldBe("question");
    }

    [Fact]
    public async Task A_title_model_that_answers_with_nothing_names_the_thread_after_its_first_message()
    {
        // A reasoning model can spend its whole output budget on reasoning and answer with no text (#59).
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent, title: "");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("Here is the plan."), Turns.Text());
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "  Plan the   migration of the billing service to the new cluster before Friday, please ")).TaskId!.Value))
            .Status.ShouldBe(DurableTaskStatus.Completed);
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ThreadTitleGenerated>().Any(), "the title");

        f.Models.Calls.Count(c => c.Context.Purpose == ModelPurpose.Title).ShouldBe(1);
        f.Store.Threads[thread].Title.ShouldBe("Plan the migration of the billing service to the new cluster…");
        (await f.EventsAsync()).Where(e => e.Type == RuntimeEvents.ThreadUpdated)
            .Any(e => e.Data["title"]?.GetValue<string>() == "Plan the migration of the billing service to the new cluster…").ShouldBeTrue();
    }

    [Fact]
    public async Task A_thread_the_user_named_keeps_its_name()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent, title: "My billing notes");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("ok"));
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "Remember the invoice numbers")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        await Task.Delay(200, RuntimeFixture.Ct);

        f.Models.Calls.ShouldNotContain(c => c.Context.Purpose == ModelPurpose.Title);
        f.Projected<ThreadTitleGenerated>().ShouldBeEmpty();
        f.Store.Threads[thread].Title.ShouldBe("My billing notes");
    }

    [Theory]
    [InlineData("How many people live in Vienna?", "How many people live in Vienna?")]
    [InlineData("  two\n\n lines\tand  tabs ", "two lines and tabs")]
    [InlineData("Plan the migration of the billing service to the new cluster before Friday", "Plan the migration of the billing service to the new cluster…")]
    [InlineData("Exactly sixty characters long, no more and no less: 1234567", "Exactly sixty characters long, no more and no less: 1234567")]
    [InlineData("Summarize this, then that, and the other thing, as well as one more,", "Summarize this, then that, and the other thing, as well as…")]
    [InlineData("https://example.com/a/very/long/path/without/any/spaces/that/goes/on/and/on", "https://example.com/a/very/long/path/without/any/spaces/that…")]
    [InlineData("   ", null)]
    public void The_fallback_title_is_the_start_of_the_first_message(string message, string? title)
    {
        var fallback = TitleTaskDefinition.FallbackTitle(message);
        fallback.ShouldBe(title);
        (fallback?.TrimEnd('…').Length ?? 0).ShouldBeLessThanOrEqualTo(TitleTaskDefinition.MaxFallbackLength);
    }

    [Fact]
    public async Task The_small_task_model_wins_over_the_default_model_for_titles()
    {
        await using var f = new RuntimeFixture();
        var small = new ModelRef(RuntimeFixture.ConnectionId, "small-model");
        var other = new ModelRef(RuntimeFixture.ConnectionId, "default-model");
        f.Store.Workspace = new Otomo.Core.Entities.Workspace { Name = "W", Settings = new WorkspaceSettings { DefaultModel = other, SmallTaskModel = small } };
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent, title: "");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("answer"));
        f.Models.Script(small, Turns.Text("Small title"));
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "question")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ThreadTitleGenerated>().Any(), "the title");

        f.Models.Calls.Single(c => c.Context.Purpose == ModelPurpose.Title).Model.ShouldBe(small);
        f.Store.Threads[thread].Title.ShouldBe("Small title");
    }

    [Fact]
    public async Task A_quick_user_run_does_not_notify_but_a_long_one_does()
    {
        RuntimeFixture? fixture = null;
        var slow = new TestTool("slow", (_, _) =>
        {
            fixture!.Clock.Advance(TimeSpan.FromMinutes(2));
            return ValueTask.FromResult(ToolResult.Text("done"));
        });
        await using var f = fixture = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(slow)));
        var agent = f.CreateAgent(name: "Builder");
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("quick"), Turns.Tools(("slow", new { })), Turns.Text("finally"));
        await f.StartAsync();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "fast one")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        f.Projected<NotificationRequested>().ShouldBeEmpty();

        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "slow one")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        var notification = f.Projected<NotificationRequested>().Single();
        notification.Kind.ShouldBe(NotificationKind.RunCompleted);
        notification.Title.ShouldBe("Builder finished");
        notification.Body.ShouldBe("Test thread");
        notification.Route.ShouldBe($"/agents/{agent.Id}/threads/{thread}");
        (await f.EventsAsync()).Count(e => e.Type == RuntimeEvents.NotificationCreated).ShouldBe(1);
    }
}
