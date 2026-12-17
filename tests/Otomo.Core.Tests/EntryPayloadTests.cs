using System.Text.Json;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Shouldly;

namespace Otomo.Core.Tests;

public sealed class EntryPayloadTests
{
    private static readonly ModelRef Model = new(Guid.CreateVersion7(), "model-x");
    private static readonly FileRef File = new(Guid.CreateVersion7(), "a.png", "image/png", 42);
    private static readonly JsonElement Json = JsonElement.Parse("""{"a":1}""");

    public static TheoryData<string, object> Samples() => new()
    {
        { EntryTypes.UserMessage, new UserMessagePayload("Hi", [File], SubmissionSource.User) },
        { EntryTypes.AssistantMessage, new AssistantMessagePayload("Hello", "thinking", [new ToolCallRef("c1", "shell", """{"cmd":"ls"}""")], AssistantMessageState.Complete, Model, Guid.CreateVersion7()) },
        { EntryTypes.ToolResult, new ToolResultPayload("c1", ToolResultStatus.Ok, [ToolContent.FromText("out"), ToolContent.FromJson(Json), ToolContent.FromImage(File)], false) },
        { EntryTypes.InputRequest, new InputRequestPayload(Guid.CreateVersion7(), InputRequestKind.Approval, Json) },
        { EntryTypes.InputResponse, new InputResponsePayload(Guid.CreateVersion7(), Json, InputAnsweredBy.Timeout) },
        { EntryTypes.ArtifactPublished, new ArtifactPublishedPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), "Report", OutputKind.Docx) },
        { EntryTypes.Delegation, new DelegationPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DelegationMode.Async) },
        { EntryTypes.GuestTurn, new GuestTurnPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 12) },
        {
            EntryTypes.GuestMessage, new GuestMessagePayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 12, GuestTurnStatus.Failed,
                "Partial", false, [new ArtifactRef(Guid.CreateVersion7(), Guid.CreateVersion7(), "Notes", OutputKind.Markdown)], new GuestTurnError("run_failed", "It broke."))
        },
        { EntryTypes.MentionContext, new MentionContextPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), "ada", "Ada", "Plans", "[user] hello") },
        { EntryTypes.Compaction, new CompactionPayload("summary", 41) },
        { EntryTypes.Notice, new NoticePayload(NoticeLevel.Warning, "sandbox_started", "Sandbox started") },
        { EntryTypes.Error, new ErrorPayload("provider_unavailable", "Down", true) },
        { EntryTypes.ExternalEvent, new ExternalEventPayload("claude-code", Json) },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void Payloads_round_trip_through_json(string type, object payload)
    {
        var payloadType = EntryTypes.PayloadTypes[type];
        payload.ShouldBeOfType(payloadType);

        var json = JsonSerializer.Serialize(payload, payloadType, OtomoJson.Options);
        var back = JsonSerializer.Deserialize(json, payloadType, OtomoJson.Options);

        JsonSerializer.Serialize(back, payloadType, OtomoJson.Options).ShouldBe(json);
    }

    [Fact]
    public void Every_entry_type_has_a_sample() =>
        Samples().Select(row => (string)row.Data.Item1).ShouldBe(EntryTypes.PayloadTypes.Keys, ignoreOrder: true);

    [Fact]
    public void Enums_are_serialized_as_camel_case_strings()
    {
        var json = JsonSerializer.Serialize(new NoticePayload(NoticeLevel.Info, "x", "y"), OtomoJson.Options);
        json.ShouldBe("""{"level":"Info","code":"x","text":"y"}""");
    }

    [Fact]
    public void Default_agent_config_round_trips_and_uses_the_default_tool_set()
    {
        var config = new AgentConfig();
        config.Tools.EnabledBuiltins.ShouldBe(BuiltinToolNames.DefaultSet);
        var json = JsonSerializer.Serialize(config, OtomoJson.Options);
        JsonSerializer.Serialize(JsonSerializer.Deserialize<AgentConfig>(json, OtomoJson.Options), OtomoJson.Options).ShouldBe(json);
    }
}
