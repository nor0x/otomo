using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Providers.Adapters;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MI-02: the Mistral adapter against fixtures in Mistral's documented shapes (spec 33 §6.1, §6.3, §6.4).</summary>
public sealed class MistralAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<ChatMessage> Hello => [new(ChatRole.System, "You are terse."), new(ChatRole.User, "Say hello.") { AuthorName = "ada" }];

    private static readonly AIFunctionDeclaration WebFetch =
        AIFunctionFactory.CreateDeclaration("web_fetch", "Fetch a URL", AIJsonUtilities.CreateJsonSchema(typeof(FetchArgs)));

    /// <summary>OpenAI request fields Mistral's schema rejects (spec 33 §6.1, left column).</summary>
    private static readonly string[] Rejected = ["stream_options", "max_completion_tokens", "seed", "user", "store", "metadata", "service_tier"];

    private static void ShouldBeMistralShaped(JsonNode? body)
    {
        var json = body!.AsObject();
        foreach (var field in Rejected)
        {
            json.ContainsKey(field).ShouldBeFalse(field);
        }
        json["messages"]!.AsArray().OfType<JsonObject>().ShouldAllBe(m => !m.ContainsKey("name"));
    }

    [Fact]
    public async Task Chats_with_the_global_endpoint_and_reports_cached_usage()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-latest");

        var response = await chat.GetResponseAsync(Hello, new ChatOptions { MaxOutputTokens = 300, Seed = 42 }, Ct);

        response.Text.ShouldBe("Hello from Mistral.");
        response.Usage!.InputTokenCount.ShouldBe(1200);
        response.Usage.CachedInputTokenCount.ShouldBe(1024);
        response.Usage.OutputTokenCount.ShouldBe(9);
        var request = host.Http.Single("/v1/chat/completions");
        request.Uri.Host.ShouldBe("api.mistral.ai");
        request.Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
        var body = request.Json!;
        ShouldBeMistralShaped(body);
        body["model"]!.GetValue<string>().ShouldBe("mistral-small-latest");
        body["max_tokens"]!.GetValue<int>().ShouldBe(300);
        body["random_seed"]!.GetValue<long>().ShouldBe(42);
    }

    [Theory]
    [InlineData(MistralAdapter.EuBaseUrl, "api.eu.mistral.ai")]
    [InlineData(MistralAdapter.UsBaseUrl, "api.us.mistral.ai")]
    [InlineData("https://llm-proxy.example.com/v1", "llm-proxy.example.com")]
    public async Task Uses_the_connections_region_or_custom_url(string baseUrl, string host)
    {
        await using var test = ProviderTestHost.Create(new ReplayHttpMessageHandler().Load(ReplayHttpMessageHandler.FixturePath("mistral", "chat-text")));
        var connection = await test.AddConnectionAsync(ProviderKind.Mistral, baseUrl);
        var response = await (await test.ChatAsync(connection, "mistral-small-latest")).GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from Mistral.");
        test.Http.Requests.ShouldHaveSingleItem().Uri.Host.ShouldBe(host);
    }

    [Fact]
    public async Task Streams_without_stream_options_and_reads_usage_from_the_last_chunk()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-stream");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-latest");

        var response = (await AdapterContractTests.ToListAsync(chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct))).ToChatResponse();

        response.Text.ShouldBe("Hello from Mistral.");
        response.FinishReason.ShouldBe(ChatFinishReason.Stop);
        response.Usage!.InputTokenCount.ShouldBe(14);
        response.Usage.OutputTokenCount.ShouldBe(6);
        var body = host.Http.Single("/v1/chat/completions").Json!;
        ShouldBeMistralShaped(body);
        body["stream"]!.GetValue<bool>().ShouldBeTrue();
        host.Store.Usage.ShouldHaveSingleItem().InputTokens.ShouldBe(14);
    }

    [Fact]
    public async Task Tool_calls_with_object_arguments_round_trip_with_mistrals_ids()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-tool-call", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-latest");
        var options = new ChatOptions { Tools = [WebFetch], ToolMode = ChatToolMode.RequireAny };

        var first = await chat.GetResponseAsync(Hello, options, Ct);

        var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        call.Name.ShouldBe("web_fetch");
        call.CallId.ShouldBe("D681PevKs");
        call.Arguments!["url"]!.ToString().ShouldBe("https://example.com");
        first.FinishReason.ShouldBe(ChatFinishReason.ToolCalls);
        var firstBody = host.Http.Requests[0].Json!;
        firstBody["tool_choice"]!.GetValue<string>().ShouldBe("required");
        firstBody["tools"]![0]!["function"]!["name"]!.GetValue<string>().ShouldBe("web_fetch");

        List<ChatMessage> history = [.. Hello, .. first.Messages, new(ChatRole.Tool, [new FunctionResultContent("D681PevKs", "<html>ok</html>")])];
        (await chat.GetResponseAsync(history, options, Ct)).Text.ShouldBe("Hello from Mistral.");

        var messages = host.Http.Requests[1].Json!["messages"]!.AsArray();
        var assistant = messages.Single(m => m!["role"]!.GetValue<string>() == "assistant")!;
        assistant["tool_calls"]![0]!["id"]!.GetValue<string>().ShouldBe("D681PevKs");
        JsonNode.Parse(assistant["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>())!["url"]!.GetValue<string>().ShouldBe("https://example.com");
        messages.Single(m => m!["role"]!.GetValue<string>() == "tool")!["tool_call_id"]!.GetValue<string>().ShouldBe("D681PevKs");
        ShouldBeMistralShaped(host.Http.Requests[1].Json);
    }

    [Fact]
    public async Task Streamed_tool_calls_with_object_arguments_are_parsed()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-stream-tool-call");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-latest");

        var response = (await AdapterContractTests.ToListAsync(chat.GetStreamingResponseAsync(Hello, new ChatOptions { Tools = [WebFetch] }, Ct))).ToChatResponse();

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        call.CallId.ShouldBe("a1B2c3D4e");
        call.Arguments!["url"]!.ToString().ShouldBe("https://example.com");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_length_is_a_length_finish(bool streaming)
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", streaming ? "chat-stream-model-length" : "chat-model-length");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-latest");

        var response = streaming
            ? (await AdapterContractTests.ToListAsync(chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct))).ToChatResponse()
            : await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello fr");
        response.FinishReason.ShouldBe(ChatFinishReason.Length);
    }

    [Fact]
    public async Task Finish_reason_error_is_an_unavailable_model()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-finish-error", "chat-finish-error", "chat-finish-error", "chat-finish-error");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        var error = await Should.ThrowAsync<ModelCallException>(async () =>
            await (await host.ChatAsync(connection, "mistral-small-latest")).GetResponseAsync(Hello, cancellationToken: Ct));

        error.Kind.ShouldBe(ModelCallErrorKind.Unavailable);
    }

    [Fact]
    public async Task Embeds_with_mistral_embed()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "embeddings");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        host.Adapter(ProviderKind.Mistral).EmbeddingBatchSize.ShouldBe(96);
        var generator = await host.Factory.GetEmbeddingGeneratorAsync(new ModelRef(connection.Id, "mistral-embed"), new ModelCallContext(ModelPurpose.Embedding), Ct);

        var result = await generator.GenerateAsync(["hello"], cancellationToken: Ct);

        result.ShouldHaveSingleItem().Vector.ToArray().ShouldBe([0.125f, -0.5f, 0.75f]);
        result.Usage!.InputTokenCount.ShouldBe(3);
        var body = host.Http.Single("/v1/embeddings").Json!.AsObject();
        body["model"]!.GetValue<string>().ShouldBe("mistral-embed");
        body.ContainsKey("encoding_format").ShouldBeFalse();
        body.ContainsKey("user").ShouldBeFalse();
    }

    [Fact]
    public async Task Discovery_keeps_chat_and_embedding_models_with_their_capabilities()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        var models = (await host.Adapter(ProviderKind.Mistral).DiscoverModelsAsync(connection, "sk-test-key-1234567890", Ct)).ToDictionary(m => m.ModelId);

        models.Keys.ShouldBe(
            ["mistral-large-2512", "mistral-large-latest", "mistral-small-2603", "magistral-medium-2509", "codestral-2508", "mistral-embed", "codestral-embed-2505", "mistral-medium-2505"],
            ignoreOrder: true);
        var large = models["mistral-large-latest"];
        large.ContextWindow.ShouldBe(256000);
        large.SupportsTools.ShouldBe(true);
        large.SupportsVision.ShouldBe(true);
        large.SupportsReasoning.ShouldBe(false);
        large.IsEmbedding.ShouldBe(false);
        models["mistral-small-2603"].SupportsReasoning.ShouldBe(true);      // capabilities.reasoning
        models["magistral-medium-2509"].SupportsReasoning.ShouldBe(true);   // reasoning_efforts
        models["codestral-2508"].SupportsVision.ShouldBe(false);
        var embed = models["mistral-embed"];
        embed.IsEmbedding.ShouldBe(true);
        embed.SupportsTools.ShouldBe(false);
        embed.DisplayName.ShouldBe("Mistral Embed");
        models["mistral-medium-2505"].ModelId.ShouldBe("mistral-medium-2505"); // deprecation date still ahead
        var request = host.Http.Single("/v1/models");
        request.Uri.Host.ShouldBe("api.mistral.ai");
        request.Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
    }

    [Fact]
    public async Task Discovery_errors_are_classified()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "discovery-auth");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var adapter = host.Adapter(ProviderKind.Mistral);

        var error = await Should.ThrowAsync<Exception>(async () => await adapter.DiscoverModelsAsync(connection, "sk-test-key-1234567890", Ct));

        adapter.Classify(error).Kind.ShouldBe(ModelCallErrorKind.AuthFailed);
    }

    [Theory]
    [InlineData("error-auth", ModelCallErrorKind.AuthFailed, "model_auth_failed", "rejected the API key")]
    [InlineData("error-prompt-too-long", ModelCallErrorKind.ContextTooLong, "model_context_too_long", "context window")]
    [InlineData("error-quota-api", ModelCallErrorKind.QuotaExceeded, "model_quota_exceeded", "API allowance is used up")]
    [InlineData("error-quota-vibe", ModelCallErrorKind.QuotaExceeded, "model_quota_exceeded", "Vibe allowance is used up")]
    [InlineData("error-credits", ModelCallErrorKind.QuotaExceeded, "model_quota_exceeded", "out of credits")]
    [InlineData("error-no-api-usage", ModelCallErrorKind.QuotaExceeded, "model_quota_exceeded", "includes no API usage")]
    [InlineData("error-invalid", ModelCallErrorKind.InvalidRequest, "model_invalid_request", "rejected the request")]
    public async Task Errors_that_are_not_retried(string fixture, ModelCallErrorKind kind, string code, string message)
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", fixture);
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        var error = await Should.ThrowAsync<ModelCallException>(async () =>
            await (await host.ChatAsync(connection, "mistral-small-latest")).GetResponseAsync(Hello, cancellationToken: Ct));

        error.Kind.ShouldBe(kind);
        error.ErrorCode.ShouldBe(code);
        error.Message.ShouldContain(message);
        error.IsTransient.ShouldBeFalse();
        host.Delays.Waits.ShouldBeEmpty();
        host.Http.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("error-rate-limit", ModelCallErrorKind.RateLimited)]
    [InlineData("error-unavailable", ModelCallErrorKind.Unavailable)]
    public async Task Rate_limits_and_outages_are_retried(string fixture, ModelCallErrorKind kind)
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", fixture, "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        var response = await (await host.ChatAsync(connection, "mistral-small-latest")).GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from Mistral.");
        host.Delays.Waits.Count.ShouldBe(1);
        if (kind == ModelCallErrorKind.RateLimited)
        {
            host.Delays.Waits[0].ShouldBe(TimeSpan.FromSeconds(3)); // Retry-After
        }
    }

    [Fact]
    public void A_402_from_any_provider_is_quota_exceeded()
    {
        var error = ModelErrorClassifier.Classify(
            new Http.ProviderHttpException(System.Net.HttpStatusCode.PaymentRequired, """{"error":{"message":"Insufficient credits","code":402}}""", null), "OpenRouter");

        error.Kind.ShouldBe(ModelCallErrorKind.QuotaExceeded);
        error.Message.ShouldContain("OpenRouter reports that the budget or credits behind the key are used up");
    }

    [Fact]
    public void The_request_rewrite_follows_the_field_table()
    {
        var body = JsonNode.Parse("""
            {"model":"m","messages":[{"role":"developer","content":"x"},{"role":"user","name":"ada","content":"y"}],
             "stream":true,"stream_options":{"include_usage":true},"max_completion_tokens":5,"seed":7,"user":"u","store":false,
             "metadata":{},"service_tier":"auto","tool_choice":"required","parallel_tool_calls":true}
            """)!.AsObject();

        MistralRequestPolicy.RewriteChatRequest(body);

        JsonNode.DeepEquals(body, JsonNode.Parse("""
            {"model":"m","messages":[{"role":"system","content":"x"},{"role":"user","content":"y"}],
             "stream":true,"tool_choice":"required","parallel_tool_calls":true,"max_tokens":5,"random_seed":7}
            """)).ShouldBeTrue(body.ToJsonString());
    }

    [Fact]
    public void Unchanged_chunks_are_passed_through_as_they_are()
    {
        const string chunk = """{"choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":null}]}""";
        MistralRequestPolicy.RewriteChatJson(chunk).ShouldBeSameAs(chunk);
        MistralRequestPolicy.RewriteChatJson("""{"finish_reason":""").ShouldBe("""{"finish_reason":""");
    }

    private sealed record FetchArgs(string Url);
}
