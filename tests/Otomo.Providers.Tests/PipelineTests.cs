using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Adapters;
using Otomo.Providers.Fake;
using Otomo.Providers.Http;
using Otomo.Providers.Pipeline;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MP-05 (factory and cache), MP-06 (retries and errors), MP-07 (metering), MP-08 (Anthropic caching, reasoning).</summary>
public sealed class PipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<ChatMessage> Hello => [new(ChatRole.System, "You are terse."), new(ChatRole.User, "Say hello.")];

    private static JsonObject TextResponse(string text) => new()
    {
        ["status"] = 200,
        ["body"] = JsonNode.Parse($$$"""
            {"id":"c","object":"chat.completion","created":1,"model":"m",
             "choices":[{"index":0,"message":{"role":"assistant","content":"{{{text}}}"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
            """),
    };

    // MP-05

    [Fact]
    public async Task Updating_a_connections_key_makes_the_next_call_use_the_new_key()
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("POST", "/v1/chat/completions", TextResponse("one")).Add("POST", "/v1/chat/completions", TextResponse("two"));
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1", apiKey: "first-key-0000");
        await (await host.ChatAsync(connection, "m")).GetResponseAsync(Hello, cancellationToken: Ct);

        await host.Secrets.UpdateValueAsync(connection.ApiKeySecretId!.Value, "second-key-0000", Ct);
        host.Factory.Evict(connection.Id);
        await (await host.ChatAsync(connection, "m")).GetResponseAsync(Hello, cancellationToken: Ct);

        host.Http.Requests.Select(r => r.Headers["Authorization"]).ShouldBe(["Bearer first-key-0000", "Bearer second-key-0000"]);
    }

    [Fact]
    public async Task Clients_are_cached_and_rebuilt_when_the_connection_changes()
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1");

        await host.ChatAsync(connection, "m");
        await host.ChatAsync(connection, "m");
        host.Secrets.RevealPurposes.Count.ShouldBe(1);

        connection.ConcurrencyStamp++; // the connection was edited (new base URL, headers, ...)
        await host.ChatAsync(connection, "m");
        host.Secrets.RevealPurposes.Count.ShouldBe(2);
        host.Secrets.RevealPurposes.ShouldAllBe(p => p == $"provider:{connection.Id}");
    }

    [Fact]
    public async Task Disabled_and_unknown_connections_are_refused()
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        connection.Enabled = false;

        (await Should.ThrowAsync<OtomoException>(async () => await host.ChatAsync(connection, "m"))).ErrorCode.ShouldBe("provider_disabled");
        (await Should.ThrowAsync<OtomoException>(async () =>
            await host.Factory.GetChatClientAsync(new ModelRef(Guid.NewGuid(), "m"), new ModelCallContext(ModelPurpose.Chat), Ct)))
            .ErrorCode.ShouldBe("provider_not_found");
    }

    [Fact]
    public async Task Fake_kind_exists_only_when_enabled()
    {
        await using (var host = ProviderTestHost.Create())
        {
            host.Services.GetService(typeof(Catalog.ProviderAdapters)).ShouldBeOfType<Catalog.ProviderAdapters>().IsAvailable(ProviderKind.Fake).ShouldBeFalse();
        }
        await using (var host = ProviderTestHost.Create(settings: new() { ["Otomo:Testing:EnableFakeProvider"] = "true" }))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.Fake, apiKey: null);
            var response = await (await host.ChatAsync(connection, FakeProviderAdapter.EchoModel)).GetResponseAsync("ping", cancellationToken: Ct);
            response.Text.ShouldBe("Echo: ping");
        }
    }

    // MP-06

    [Fact]
    public async Task Rate_limit_with_retry_after_is_honored()
    {
        await using var host = ProviderTestHost.Create(ReplayHttpMessageHandler.FromFixtures("openai", "error-rate-limit", "responses-text"));
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);

        var response = await (await host.ChatAsync(connection, "gpt-5-mini")).GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from OpenAI.");
        host.Delays.Waits.ShouldBe([TimeSpan.FromSeconds(7)]);
        host.Http.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Retries_stop_after_the_limit_with_a_classified_error()
    {
        await using var host = ProviderTestHost.Create(ReplayHttpMessageHandler.FromFixtures("anthropic",
            "error-overloaded", "error-overloaded", "error-overloaded", "error-overloaded"));
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);

        var error = await Should.ThrowAsync<ModelCallException>(async () =>
            await (await host.ChatAsync(connection, "claude-sonnet-4-5")).GetResponseAsync(Hello, cancellationToken: Ct));

        error.Kind.ShouldBe(ModelCallErrorKind.Unavailable);
        error.HttpStatus.ShouldBe(529);
        host.Http.Requests.Count.ShouldBe(4); // first attempt + 3 retries
        host.Delays.Waits.Count.ShouldBe(3);
        host.Delays.Waits[0].ShouldBeInRange(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1));
        host.Delays.Waits[1].ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        host.Delays.Waits[2].ShouldBeInRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Auth_failures_are_not_retried()
    {
        await using var host = ProviderTestHost.FromFixtures("openai", "error-auth");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);

        var error = await Should.ThrowAsync<ModelCallException>(async () =>
            await (await host.ChatAsync(connection, "gpt-5-mini")).GetResponseAsync(Hello, cancellationToken: Ct));

        error.Kind.ShouldBe(ModelCallErrorKind.AuthFailed);
        error.ErrorCode.ShouldBe("model_auth_failed");
        host.Delays.Waits.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, "openai", null, "gpt-5-mini")]
    [InlineData(ProviderKind.Anthropic, "anthropic", null, "claude-sonnet-4-5")]
    [InlineData(ProviderKind.OpenRouter, "openrouter", null, "meta-llama/llama-3.1-8b-instruct")]
    [InlineData(ProviderKind.OpenAICompatible, "openai-compatible", "http://localhost:8000/v1", "qwen")]
    public async Task Context_too_long_is_detected_per_provider(ProviderKind kind, string fixtureKind, string? baseUrl, string modelId)
    {
        var fixture = kind == ProviderKind.Anthropic ? "error-prompt-too-long" : "error-context-length";
        await using var host = ProviderTestHost.FromFixtures(fixtureKind, fixture);
        var connection = await host.AddConnectionAsync(kind, baseUrl);

        var error = await Should.ThrowAsync<ModelCallException>(async () =>
            await (await host.ChatAsync(connection, modelId)).GetResponseAsync(Hello, cancellationToken: Ct));

        error.Kind.ShouldBe(ModelCallErrorKind.ContextTooLong);
        host.Delays.Waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task Streaming_is_retried_before_the_first_chunk_only()
    {
        var inner = new FakeChatClient(
            new ScriptedTurn { Error = new ScriptedError(ModelCallErrorKind.RateLimited, RetryAfterSeconds: 2) },
            new ScriptedTurn { Text = ["a", "b", "c"], Error = new ScriptedError(ModelCallErrorKind.Unavailable), ErrorAfterChunks = 2 });
        var delays = new List<TimeSpan>();
        using var client = new RetryingChatClient(inner, e => ModelErrorClassifier.Classify(e, "Test"),
            new RetrySettings { Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; } });

        var received = new List<string>();
        var error = await Should.ThrowAsync<ModelCallException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Hello, cancellationToken: Ct))
            {
                received.Add(update.Text);
            }
        });

        error.Kind.ShouldBe(ModelCallErrorKind.Unavailable);
        received.ShouldBe(["a", "b"]);
        delays.ShouldBe([TimeSpan.FromSeconds(2)]);
        inner.Requests.Count.ShouldBe(2); // no third attempt after content was yielded
    }

    [Fact]
    public async Task Callers_cancellation_is_not_turned_into_an_error()
    {
        using var cts = new CancellationTokenSource();
        var inner = new FakeChatClient(new ScriptedTurn { Text = ["a"], DelayMs = 10_000 });
        using var client = new RetryingChatClient(inner, e => ModelErrorClassifier.Classify(e, "Test"), new RetrySettings());
        cts.CancelAfter(50);
        await Should.ThrowAsync<OperationCanceledException>(() => client.GetResponseAsync(Hello, cancellationToken: cts.Token));
    }

    [Fact]
    public void Network_failures_are_unavailable_and_retry_after_dates_parse()
    {
        ModelErrorClassifier.Classify(new HttpRequestException("reset", new IOException("Connection reset by peer")), "X").Kind
            .ShouldBe(ModelCallErrorKind.Unavailable);
        ModelErrorClassifier.Classify(new TaskCanceledException("timeout", new TimeoutException()), "X").Kind.ShouldBe(ModelCallErrorKind.Unavailable);
        ModelErrorClassifier.Classify(new InvalidOperationException("odd"), "X").Kind.ShouldBe(ModelCallErrorKind.Unknown);
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
        ResponseCaptureHandler.ParseRetryAfter(new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(30)), now)
            .ShouldBe(TimeSpan.FromSeconds(30));
    }

    // MP-07

    [Fact]
    public async Task Usage_is_recorded_with_cost_in_micro_usd()
    {
        await using var host = ProviderTestHost.Create(settings: new() { ["Otomo:Testing:EnableFakeProvider"] = "true" });
        var connection = await host.AddConnectionAsync(ProviderKind.Fake, apiKey: null);
        // $3 / $15 / $0.30 per million tokens
        host.AddModel(connection.Id, FakeProviderAdapter.EchoModel, inputPrice: 3_000_000, outputPrice: 15_000_000, cachedPrice: 300_000);
        var agentId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var chat = await host.ChatAsync(connection, FakeProviderAdapter.EchoModel, new ModelCallContext(ModelPurpose.Chat, agentId, runId, stepId));

        await chat.GetResponseAsync(new string('x', 4_000), cancellationToken: Ct);

        var record = host.Store.Usage.ShouldHaveSingleItem();
        (record.AgentId, record.RunId, record.StepId).ShouldBe((agentId, runId, stepId));
        (record.ConnectionId, record.ModelId, record.Purpose).ShouldBe((connection.Id, "echo", ModelPurpose.Chat));
        (record.InputTokens, record.OutputTokens).ShouldBe((1000, 1000));
        record.CostMicroUsd.ShouldBe(18_000); // 1000 × $3/M + 1000 × $15/M = $0.018
        record.WorkspaceId.ShouldBe(WellKnownIds.DefaultWorkspace);
    }

    [Fact]
    public async Task Usage_is_counted_in_the_model_meters()
    {
        var measurements = new System.Collections.Concurrent.ConcurrentBag<(string Name, double Value, string? Direction, object? Model)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ModelTelemetry.Name)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        void Add(System.Diagnostics.Metrics.Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? direction = null;
            object? model = null;
            foreach (var (key, value) in tags)
            {
                direction = key == "direction" ? value as string : direction;
                model = key == "gen_ai.request.model" ? value : model;
            }
            measurements.Add((i.Name, v, direction, model));
        }
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
        listener.Start();
        await using var host = ProviderTestHost.Create(settings: new() { ["Otomo:Testing:EnableFakeProvider"] = "true" });
        var connection = await host.AddConnectionAsync(ProviderKind.Fake, apiKey: null);
        host.AddModel(connection.Id, FakeProviderAdapter.EchoModel, inputPrice: 3_000_000, outputPrice: 15_000_000, cachedPrice: 300_000);
        var chat = await host.ChatAsync(connection, FakeProviderAdapter.EchoModel, new ModelCallContext(ModelPurpose.Chat, Guid.NewGuid(), Guid.NewGuid()));

        await chat.GetResponseAsync(new string('x', 4_000), cancellationToken: Ct);

        measurements.ShouldContain(m => m.Name == "otomo.model.tokens" && m.Direction == "input" && m.Value == 1000 && Equals(m.Model, "echo"));
        measurements.ShouldContain(m => m.Name == "otomo.model.tokens" && m.Direction == "output" && m.Value == 1000);
        measurements.ShouldContain(m => m.Name == "otomo.model.cost_usd" && Math.Abs(m.Value - 0.018) < 1e-9);
    }

    [Fact]
    public void Cost_bills_cached_tokens_at_the_cached_price_and_is_null_without_prices()
    {
        var model = new ModelInfo { InputPricePerMTokMicroUsd = 3_000_000, OutputPricePerMTokMicroUsd = 15_000_000, CachedInputPricePerMTokMicroUsd = 300_000 };
        var usage = new UsageDetails { InputTokenCount = 1_000_000, CachedInputTokenCount = 800_000, OutputTokenCount = 100_000 };

        // 200k × $3/M + 800k × $0.30/M + 100k × $15/M = $0.60 + $0.24 + $1.50
        UsageCost.ComputeMicroUsd(usage, model).ShouldBe(2_340_000);
        UsageCost.ComputeMicroUsd(usage, new ModelInfo()).ShouldBeNull();
        UsageCost.ComputeMicroUsd(usage, null).ShouldBeNull();
    }

    [Fact]
    public async Task Streams_are_metered_at_the_end_and_missing_prices_cost_zero()
    {
        await using var host = ProviderTestHost.FromFixtures("openrouter", "chat-stream");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);
        var chat = await host.ChatAsync(connection, "google/gemini-2.5-flash", new ModelCallContext(ModelPurpose.Title));

        await foreach (var _ in chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct))
        {
            host.Store.Usage.ShouldBeEmpty();
        }

        var record = host.Store.Usage.ShouldHaveSingleItem();
        (record.InputTokens, record.OutputTokens, record.CostMicroUsd, record.Purpose).ShouldBe((14, 6, 0, ModelPurpose.Title));
    }

    [Fact]
    public async Task Metering_does_not_leak_the_call_context_to_the_provider()
    {
        await using var host = ProviderTestHost.FromFixtures("openai-compatible", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1");
        await (await host.ChatAsync(connection, "m")).GetResponseAsync(Hello, cancellationToken: Ct);
        host.Http.Single("/v1/chat/completions").Body!.ShouldNotContain(ModelCallContextProperty.Key);
    }

    // MP-08

    [Fact]
    public async Task Anthropic_requests_carry_cache_breakpoints_and_report_cached_tokens()
    {
        await using var host = ProviderTestHost.FromFixtures("anthropic", "messages-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
        host.AddModel(connection.Id, "claude-sonnet-4-5", inputPrice: 3_000_000, outputPrice: 15_000_000, cachedPrice: 300_000);
        var tool = AIFunctionFactory.CreateDeclaration("web_fetch", "Fetch a URL", AIJsonUtilities.CreateJsonSchema(typeof(string)));
        List<ChatMessage> history =
        [
            new(ChatRole.System, "You are terse."),
            new(ChatRole.User, "First question"),
            new(ChatRole.Assistant, "First answer"),
            new(ChatRole.User, "Second question"),
        ];

        var response = await (await host.ChatAsync(connection, "claude-sonnet-4-5")).GetResponseAsync(history, new ChatOptions { Tools = [tool] }, Ct);

        var body = host.Http.Single("/v1/messages").Json!;
        body["system"]!.AsArray().Last()!["cache_control"]!["type"]!.GetValue<string>().ShouldBe("ephemeral");
        var messages = body["messages"]!.AsArray();
        messages.Last()!["content"]!.AsArray().Last()!["cache_control"].ShouldNotBeNull();
        messages[0]!["content"]!.ToJsonString().ShouldNotContain("cache_control");
        history.SelectMany(m => m.Contents).ShouldAllBe(c => c.AdditionalProperties == null); // caller's messages untouched

        response.Usage!.CachedInputTokenCount.ShouldBe(1500);
        var record = host.Store.Usage.ShouldHaveSingleItem();
        record.CachedInputTokens.ShouldBe(1500);
        record.InputTokens.ShouldBeGreaterThanOrEqualTo(1500);
    }

    [Fact]
    public async Task Instructions_in_options_become_a_cached_system_prompt()
    {
        await using var host = ProviderTestHost.FromFixtures("anthropic", "messages-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
        await (await host.ChatAsync(connection, "claude-sonnet-4-5"))
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Instructions = "Be brief." }, Ct);

        var system = host.Http.Single("/v1/messages").Json!["system"]!.AsArray().Single()!;
        system["text"]!.GetValue<string>().ShouldBe("Be brief.");
        system["cache_control"].ShouldNotBeNull();
    }

    [Fact]
    public async Task Reasoning_effort_maps_to_each_providers_option()
    {
        var reasoning = new ChatOptions { Reasoning = ReasoningMapping.ToReasoningOptions(Core.ReasoningEffort.High) };

        await using (var host = ProviderTestHost.FromFixtures("openai", "responses-text"))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
            host.AddModel(connection.Id, "gpt-5-mini", reasoning: true);
            await (await host.ChatAsync(connection, "gpt-5-mini")).GetResponseAsync(Hello, reasoning, Ct);
            host.Http.Single("/v1/responses").Json!["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("high");
        }
        await using (var host = ProviderTestHost.FromFixtures("anthropic", "messages-text"))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
            host.AddModel(connection.Id, "claude-sonnet-4-5", reasoning: true);
            await (await host.ChatAsync(connection, "claude-sonnet-4-5")).GetResponseAsync(Hello, reasoning, Ct);
            var thinking = host.Http.Single("/v1/messages").Json!["thinking"]!;
            thinking["type"]!.GetValue<string>().ShouldBe("enabled"); // extended thinking with a budget for 4.5 models
            thinking["budget_tokens"]!.GetValue<int>().ShouldBeGreaterThan(0);
        }
        await using (var host = ProviderTestHost.FromFixtures("openrouter", "chat-text"))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);
            host.AddModel(connection.Id, "openai/gpt-5-mini", reasoning: true);
            await (await host.ChatAsync(connection, "openai/gpt-5-mini")).GetResponseAsync(Hello, reasoning, Ct);
            var body = host.Http.Single("/api/v1/chat/completions").Json!.AsObject();
            body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("high");
            body.ContainsKey("reasoning_effort").ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Reasoning_effort_is_ignored_for_models_without_reasoning()
    {
        await using var host = ProviderTestHost.FromFixtures("openai-compatible", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1");
        host.AddModel(connection.Id, "qwen", reasoning: false);

        await (await host.ChatAsync(connection, "qwen")).GetResponseAsync(Hello,
            new ChatOptions { Reasoning = ReasoningMapping.ToReasoningOptions(Core.ReasoningEffort.High) }, Ct);

        host.Http.Single("/v1/chat/completions").Body!.ShouldNotContain("reasoning");
    }
}
