using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Providers.Adapters;
using Otomo.Providers.Catalog;
using Otomo.Providers.Pipeline;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MI-03: Mistral's thinking chunks, reasoning efforts, catalog prices and regional prices (spec 33 §6.2, §6.3).</summary>
public sealed class MistralReasoningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<ChatMessage> Hello => [new(ChatRole.User, "Say hello.")];

    private static ChatOptions Effort(Core.ReasoningEffort effort) => new() { Reasoning = ReasoningMapping.ToReasoningOptions(effort) };

    [Fact]
    public async Task Thinking_chunks_become_reasoning_and_stay_out_of_the_text()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-reasoning");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        var response = await (await host.ChatAsync(connection, "mistral-small-2603")).GetResponseAsync(Hello, cancellationToken: Ct);

        response.Text.ShouldBe("Hello from Mistral.");
        var contents = response.Messages.Single().Contents;
        contents[0].ShouldBeOfType<TextReasoningContent>().Text.ShouldBe("The user wants a greeting. Keep it short.");
        contents.OfType<TextContent>().Single().Text.ShouldBe("Hello from Mistral.");
        response.Usage!.OutputTokenCount.ShouldBe(30);
    }

    [Fact]
    public async Task Streamed_thinking_comes_before_the_text_it_precedes()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-stream-reasoning");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-2603");

        var updates = await AdapterContractTests.ToListAsync(chat.GetStreamingResponseAsync(Hello, cancellationToken: Ct));

        var sequence = updates.SelectMany(u => u.Contents)
            .Select(c => c switch { TextReasoningContent r => "R:" + r.Text, TextContent t when t.Text.Length > 0 => "T:" + t.Text, _ => null })
            .OfType<string>()
            .ToList();
        sequence.ShouldBe(["R:The user wants ", "R:a greeting.", "T:Hello ", "T:from Mistral."]);
        var response = updates.ToChatResponse();
        response.Text.ShouldBe("Hello from Mistral.");
        response.Usage!.OutputTokenCount.ShouldBe(30);
    }

    [Fact]
    public async Task Thinking_is_not_sent_back_in_later_requests()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-reasoning", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        var chat = await host.ChatAsync(connection, "mistral-small-2603");
        var first = await chat.GetResponseAsync(Hello, cancellationToken: Ct);

        await chat.GetResponseAsync([.. Hello, .. first.Messages, new(ChatRole.User, "Again.")], cancellationToken: Ct);

        var second = host.Http.Requests[1];
        second.Body!.ShouldNotContain("The user wants a greeting");
        second.Json!["messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "assistant")!["content"]!.ToJsonString()
            .ShouldContain("Hello from Mistral.");
    }

    [Theory]
    [InlineData(Core.ReasoningEffort.High, "high")]      // listed
    [InlineData(Core.ReasoningEffort.None, "none")]      // listed
    [InlineData(Core.ReasoningEffort.Medium, "high")]    // nearest
    [InlineData(Core.ReasoningEffort.Low, "none")]       // tie between none and high → the lower one
    public async Task The_effort_is_mapped_to_a_level_the_model_lists(Core.ReasoningEffort effort, string sent)
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "model-efforts", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        host.AddModel(connection.Id, "mistral-small-2603", reasoning: true);

        await (await host.ChatAsync(connection, "mistral-small-2603")).GetResponseAsync(Hello, Effort(effort), Ct);

        host.Http.Single("/v1/models/mistral-small-2603").Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
        var body = host.Http.Single("/v1/chat/completions").Json!.AsObject();
        body["reasoning_effort"]!.GetValue<string>().ShouldBe(sent);
        body.ContainsKey("reasoning").ShouldBeFalse();
    }

    [Fact]
    public async Task A_model_without_none_gets_its_lowest_level_and_the_lookup_is_cached()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "model-efforts-high-only", "chat-text", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        host.AddModel(connection.Id, "mistral-large-4-0", reasoning: true);
        var chat = await host.ChatAsync(connection, "mistral-large-4-0");

        await chat.GetResponseAsync(Hello, Effort(Core.ReasoningEffort.None), Ct);
        await chat.GetResponseAsync(Hello, Effort(Core.ReasoningEffort.Low), Ct);

        host.Http.Requests.Count(r => r.Uri.AbsolutePath == "/v1/models/mistral-large-4-0").ShouldBe(1);
        host.Http.Requests.Where(r => r.Uri.AbsolutePath == "/v1/chat/completions")
            .Select(r => r.Json!["reasoning_effort"]!.GetValue<string>()).ShouldBe(["high", "high"]);
    }

    [Fact]
    public async Task A_failed_lookup_sends_the_requested_level()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-text"); // no /v1/models/{id} exchange: 501
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        host.AddModel(connection.Id, "mistral-small-2603", reasoning: true);

        var response = await (await host.ChatAsync(connection, "mistral-small-2603")).GetResponseAsync(Hello, Effort(Core.ReasoningEffort.Medium), Ct);

        response.Text.ShouldBe("Hello from Mistral.");
        host.Http.Single("/v1/chat/completions").Json!["reasoning_effort"]!.GetValue<string>().ShouldBe("medium");
    }

    [Fact]
    public async Task Default_effort_and_models_without_reasoning_send_nothing()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "chat-text", "chat-text");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);
        host.AddModel(connection.Id, "mistral-small-2603", reasoning: true);
        host.AddModel(connection.Id, "codestral-2508", reasoning: false);

        await (await host.ChatAsync(connection, "mistral-small-2603")).GetResponseAsync(Hello, Effort(Core.ReasoningEffort.Default), Ct);
        await (await host.ChatAsync(connection, "codestral-2508")).GetResponseAsync(Hello, Effort(Core.ReasoningEffort.High), Ct);

        host.Http.Requests.ShouldAllBe(r => r.Uri.AbsolutePath == "/v1/chat/completions" && !r.Body!.Contains("reasoning"));
    }

    [Theory]
    [InlineData("high", new[] { "low", "medium", "high" }, "high")]
    [InlineData("none", new[] { "low", "high" }, "low")]
    [InlineData("xhigh", new[] { "none", "high", "max" }, "high")]
    [InlineData("medium", new string[0], "medium")]
    [InlineData("medium", new[] { "turbo" }, "medium")]
    public void Nearest_level(string requested, string[] listed, string expected) =>
        MistralChatClient.Nearest(requested, listed).ShouldBe(expected);

    [Theory]
    [InlineData("mistral-large-4-0", "0.7", "2.1", "0.07")]
    [InlineData("mistral-large", "0.7", "2.1", "0.07")]
    [InlineData("mistral-small-2603", "0.15", "0.6", null)]
    [InlineData("mistral-small-latest", "0.15", "0.6", null)]
    [InlineData("mistral-5-flash", "0.21", "0.6", "0.025")]
    [InlineData("mistral-5-nano", "0.105", "0.3", "0.0125")]
    [InlineData("mistral-embed-2312", "0.1", "0.0", null)]
    [InlineData("codestral-embed-2505", "0.15", "0.0", null)]
    public void The_catalog_has_mistrals_published_prices(string modelId, string input, string output, string? cached)
    {
        static decimal Usd(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        var known = KnownModels.Embedded.Match(ProviderKind.Mistral, modelId).ShouldNotBeNull();
        known.InputPricePerMTokUsd.ShouldBe(Usd(input));
        known.OutputPricePerMTokUsd.ShouldBe(Usd(output));
        known.CachedInputPricePerMTokUsd.ShouldBe(cached is { } c ? Usd(c) : null);
        KnownModels.Embedded.Match(ProviderKind.Mistral, "codestral-2508").ShouldBeNull(); // no published price, no entry
    }

    [Fact]
    public void Embedding_entries_are_marked_as_embeddings()
    {
        KnownModels.Embedded.Match(ProviderKind.Mistral, "mistral-embed")!.IsEmbedding.ShouldBe(true);
        KnownModels.Embedded.Match(ProviderKind.Mistral, "mistral-large-4-0")!.IsEmbedding.ShouldBeNull();
    }

    [Theory]
    [InlineData(MistralAdapter.EuBaseUrl, true)]
    [InlineData(MistralAdapter.UsBaseUrl, true)]
    [InlineData(null, false)]
    [InlineData("https://llm-proxy.example.com/v1", false)]
    public async Task Regional_connections_pay_ten_percent_more(string? baseUrl, bool regional)
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral, baseUrl);

        var models = (await host.Adapter(ProviderKind.Mistral).DiscoverModelsAsync(connection, "sk-test-key-1234567890", Ct)).ToDictionary(m => m.ModelId);

        var small = models["mistral-small-2603"];
        var large = models["mistral-large-2512"]; // not in the catalog: no price either way
        large.InputPricePerMTokUsd.ShouldBeNull();
        if (regional)
        {
            small.InputPricePerMTokUsd.ShouldBe(0.165m);
            small.OutputPricePerMTokUsd.ShouldBe(0.66m);
            small.CachedInputPricePerMTokUsd.ShouldBeNull();
        }
        else
        {
            small.InputPricePerMTokUsd.ShouldBeNull(); // the catalog's global price applies when the rows are merged
        }
    }

    [Fact]
    public async Task A_refresh_stores_the_catalog_price_for_global_connections()
    {
        await using var host = ProviderTestHost.FromFixtures("mistral", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.Mistral);

        await host.Catalog().RefreshAsync(connection.Id, Ct);

        host.Store.Models.Single(m => m.ModelId == "mistral-small-2603").InputPricePerMTokMicroUsd.ShouldBe(150_000);
    }
}
