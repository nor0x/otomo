using Microsoft.Extensions.AI;
using Otomo.Core;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MP-01: each adapter against recorded HTTP fixtures (no live keys).</summary>
public sealed class AdapterContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<ChatMessage> Hello => [new(ChatRole.System, "You are terse."), new(ChatRole.User, "Say hello.")];

    [Fact]
    public async Task OpenAI_uses_the_responses_api_and_reports_usage()
    {
        await using var host = ProviderTestHost.FromFixtures("openai", "responses-text");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        var chat = await host.ChatAsync(connection, "gpt-5-mini");

        var response = await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from OpenAI.");
        response.Usage!.InputTokenCount.ShouldBe(1200);
        response.Usage.CachedInputTokenCount.ShouldBe(1000);
        response.Usage.OutputTokenCount.ShouldBe(50);
        var request = host.Http.Single("/v1/responses");
        request.Uri.Host.ShouldBe("api.openai.com");
        request.Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
        request.Json!["model"]!.GetValue<string>().ShouldBe("gpt-5-mini");
    }

    [Fact]
    public async Task OpenAI_maps_function_calls()
    {
        await using var host = ProviderTestHost.FromFixtures("openai", "responses-tool-call");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        var chat = await host.ChatAsync(connection, "gpt-5-mini");
        var tool = AIFunctionFactory.CreateDeclaration("web_fetch", "Fetch a URL", AIJsonUtilities.CreateJsonSchema(typeof(FetchArgs)));

        var response = await chat.GetResponseAsync(Hello, new ChatOptions { Tools = [tool] }, Ct);

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        call.Name.ShouldBe("web_fetch");
        call.CallId.ShouldBe("call_abc");
        call.Arguments!["url"]!.ToString().ShouldBe("https://example.com");
        host.Http.Single("/v1/responses").Json!["tools"]![0]!["name"]!.GetValue<string>().ShouldBe("web_fetch");
    }

    [Fact]
    public async Task Anthropic_answers_with_the_official_sdk()
    {
        await using var host = ProviderTestHost.FromFixtures("anthropic", "messages-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
        var chat = await host.ChatAsync(connection, "claude-sonnet-4-5");

        var response = await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from Claude.");
        response.Usage!.OutputTokenCount.ShouldBe(7);
        var request = host.Http.Single("/v1/messages");
        request.Uri.Host.ShouldBe("api.anthropic.com");
        request.Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
        request.Headers.ShouldContainKey("anthropic-version");
    }

    [Fact]
    public async Task Anthropic_streams_text_and_tool_calls()
    {
        await using var host = ProviderTestHost.FromFixtures("anthropic", "messages-stream");
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
        var chat = await host.ChatAsync(connection, "claude-sonnet-4-5");

        var updates = await ToListAsync(chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct));
        var response = updates.ToChatResponse();

        response.Text.ShouldBe("Let me look.");
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        call.Name.ShouldBe("web_fetch");
        call.Arguments!["url"]!.ToString().ShouldBe("https://example.com");
        response.Usage!.OutputTokenCount.ShouldBe(25);
    }

    [Fact]
    public async Task OpenRouter_streams_with_attribution_headers()
    {
        await using var host = ProviderTestHost.FromFixtures("openrouter", "chat-stream");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);
        var chat = await host.ChatAsync(connection, "google/gemini-2.5-flash");

        var response = (await ToListAsync(chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct))).ToChatResponse();

        response.Text.ShouldBe("Hello from OpenRouter.");
        response.Usage!.InputTokenCount.ShouldBe(14);
        var request = host.Http.Single("/api/v1/chat/completions");
        request.Uri.Host.ShouldBe("openrouter.ai");
        request.Headers["HTTP-Referer"].ShouldBe("https://otomo.local");
        request.Headers["X-Title"].ShouldBe("otomo");
    }

    [Fact]
    public async Task OpenAI_compatible_uses_the_base_url_and_maps_tool_calls()
    {
        await using var host = ProviderTestHost.FromFixtures("openai-compatible", "chat-tool-call");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://192.168.1.20:8080/v1", apiKey: null);
        connection.ExtraHeaders["X-Team"] = "blue";
        var chat = await host.ChatAsync(connection, "qwen2.5-7b-instruct");

        var response = await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        call.Name.ShouldBe("web_fetch");
        response.Usage!.TotalTokenCount.ShouldBe(73);
        var request = host.Http.Single("/v1/chat/completions");
        request.Uri.Authority.ShouldBe("192.168.1.20:8080");
        request.Headers["X-Team"].ShouldBe("blue");
    }

    [Fact]
    public async Task Ollama_chats_through_its_openai_compatible_endpoint()
    {
        await using var host = ProviderTestHost.FromFixtures("ollama", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Ollama, "http://localhost:11434", apiKey: null);
        var chat = await host.ChatAsync(connection, "llama3.2:3b");

        var response = await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from Ollama.");
        host.Http.Single("/v1/chat/completions").Uri.Port.ShouldBe(11434);
    }

    [Fact]
    public async Task Ollama_accepts_a_base_url_that_already_ends_in_v1()
    {
        await using var host = ProviderTestHost.FromFixtures("ollama", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Ollama, "http://localhost:11434/v1/", apiKey: null);
        var response = await (await host.ChatAsync(connection, "llama3.2:3b")).GetResponseAsync(Hello, cancellationToken: Ct);
        response.Text.ShouldBe("Hello from Ollama.");
    }

    [Fact]
    public async Task OpenAI_compatible_without_base_url_is_rejected()
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible);
        var error = await Should.ThrowAsync<OtomoException>(async () => await host.ChatAsync(connection, "x"));
        error.ErrorCode.ShouldBe("base_url_required");
    }

    // Optional live tests: run only when the key is in the environment (never in CI).
    [Theory]
    [InlineData(ProviderKind.OpenAI, "OTOMO_TEST_OPENAI_KEY", "gpt-5-nano")]
    [InlineData(ProviderKind.Anthropic, "OTOMO_TEST_ANTHROPIC_KEY", "claude-haiku-4-5")]
    [InlineData(ProviderKind.OpenRouter, "OTOMO_TEST_OPENROUTER_KEY", "openai/gpt-5-nano")]
    public async Task Live_call(ProviderKind kind, string variable, string modelId)
    {
        var key = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(key), $"{variable} is not set.");
        await using var host = ProviderTestHost.Create(new SocketsHttpHandler());
        var connection = await host.AddConnectionAsync(kind, apiKey: key);
        var response = await (await host.ChatAsync(connection, modelId)).GetResponseAsync(Hello, new ChatOptions { MaxOutputTokens = 200 }, Ct);
        response.Text.ShouldNotBeNullOrWhiteSpace();
        host.Store.Usage.ShouldHaveSingleItem();
    }

    internal static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }
        return list;
    }

    private sealed record FetchArgs(string Url);
}
