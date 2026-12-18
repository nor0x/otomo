using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Otomo.Runtime.Tools;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// Scripted models for server tests: one <see cref="FakeChatClient"/> per model ID, shared by every app instance that uses
/// this object (so a restarted server continues the same script).
/// </summary>
internal sealed class ScriptedModels : IModelClientFactory
{
    public ConcurrentDictionary<string, FakeChatClient> Clients { get; } = new(StringComparer.Ordinal);

    public FakeChatClient For(string modelId) => Clients.GetOrAdd(modelId, id => new FakeChatClient { ModelId = id });

    public FakeChatClient Script(params ScriptedTurn[] turns) => For(RuntimeTestApp.ModelId).Enqueue(turns);

    public ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
        ValueTask.FromResult<IChatClient>(For(model.ModelId));

    /// <summary>The embedding model of every connection (spec 11 tests).</summary>
    public WordEmbeddingGenerator Embeddings { get; } = new();

    /// <summary>Embedding models with their own generator (e.g. other dimensions); the rest use <see cref="Embeddings"/>.</summary>
    public ConcurrentDictionary<string, WordEmbeddingGenerator> EmbeddingModels { get; } = new(StringComparer.Ordinal);

    public ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
        ValueTask.FromResult<IEmbeddingGenerator<string, Embedding<float>>>(EmbeddingModels.GetValueOrDefault(model.ModelId) ?? Embeddings);

    public void Evict(Guid connectionId)
    {
    }
}

/// <summary>A tool made of a lambda, offered to every agent.</summary>
internal sealed class LambdaTool(string name, Func<ToolInvocation, CancellationToken, ValueTask<ToolResult>> execute, ToolRisk risk = ToolRisk.Write, ToolReplay replay = ToolReplay.Safe)
    : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(name, $"Test tool {name}.", JsonElement.Parse("""{ "type": "object" }"""),
        ToolSource.Builtin, risk, replay, ToolNeeds.None);

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) => execute(invocation, ct);
}

internal sealed class LambdaToolProvider(params IAgentTool[] tools) : IToolProvider
{
    public ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<IAgentTool>>(tools);
}

internal static class Turns
{
    public static ScriptedTurn Text(params string[] chunks) => new() { Text = chunks, Usage = new ScriptedUsage(120, 30, 20) };

    public static ScriptedTurn Tool(string name, object? args = null) => new()
    {
        ToolCalls = [new ScriptedToolCall(name, JsonSerializer.SerializeToElement(args ?? new { }), "call_1")],
        Usage = new ScriptedUsage(100, 10),
    };
}

/// <summary>Server tests of the native runtime (spec 06): a fake model connection, scripted models and helpers.</summary>
internal static class RuntimeTestApp
{
    public const string ModelId = "test-model";
    public static readonly Guid ConnectionId = Guid.Parse("01900000-0000-7000-8000-0000000000aa");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An app whose model calls go to <paramref name="models"/> and whose agents also get <paramref name="tools"/>.</summary>
    public static OtomoAppFactory Create(ScriptedModels models, IAgentTool[]? tools = null, Dictionary<string, string?>? settings = null)
    {
        var app = new OtomoAppFactory(settings);
        app.ExtraServices = services =>
        {
            services.RemoveAll<IModelClientFactory>();
            services.AddSingleton<IModelClientFactory>(models);
            if (tools is { Length: > 0 })
            {
                services.AddSingleton<IToolProvider>(new LambdaToolProvider(tools));
            }
        };
        return app;
    }

    /// <summary>Signs in, adds the model connection and creates an agent that uses it.</summary>
    public static async Task<(HttpClient Client, Guid AgentId)> SetUpAsync(OtomoAppFactory app, AgentConfig? config = null, string name = "Helper", bool approvals = false)
    {
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, config, name, approvals);
        return (client, agentId);
    }

    public static async Task AddConnectionAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        if (await db.ProviderConnections.FindAsync([ConnectionId], Ct) is null)
        {
            db.ProviderConnections.Add(new ProviderConnection { Id = ConnectionId, Name = "Scripted", Kind = ProviderKind.Fake });
            db.ModelInfos.Add(new ModelInfo
            {
                ConnectionId = ConnectionId,
                ModelId = ModelId,
                DisplayName = "Test model",
                SupportsTools = true,
                ContextWindow = 128_000,
                InputPricePerMTokMicroUsd = 1_000_000,
                OutputPricePerMTokMicroUsd = 2_000_000,
                Source = ModelInfoSource.Manual,
            });
            await db.SaveChangesAsync(Ct);
        }
    }

    /// <summary>
    /// Creates an agent on the scripted model. Unless <paramref name="approvals"/> is set, its approval mode is <c>Never</c>,
    /// so tests that are not about approvals (spec 15) run their tools without asking.
    /// </summary>
    public static async Task<Guid> CreateAgentAsync(HttpClient client, AgentConfig? config = null, string name = "Helper", bool approvals = false)
    {
        config ??= new AgentConfig();
        config = config with
        {
            Model = config.Model with { Primary = new ModelRef(ConnectionId, ModelId) },
            Approval = approvals ? config.Approval : config.Approval with { Mode = ApprovalMode.Never },
        };
        var response = await client.PostAsJsonAsync("/api/agents", new { name, config }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<AgentDto>(OtomoJson.Options, Ct))!.Id;
    }

    public static async Task<ThreadDto> CreateThreadAsync(HttpClient client, Guid agentId, string? title = "Test thread")
    {
        var response = await client.PostAsJsonAsync($"/api/agents/{agentId}/threads", new { title }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ThreadDto>(OtomoJson.Options, Ct))!;
    }

    public static async Task<SubmittedRun> SubmitAsync(HttpClient client, Guid threadId, string text, string? mode = null, string? requestId = null)
    {
        var response = await client.PostAsJsonAsync($"/api/threads/{threadId}/submissions",
            new { requestId = requestId ?? Guid.NewGuid().ToString("N"), text, mode }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SubmittedRun>(OtomoJson.Options, Ct))!;
    }

    public static Task<RunDto> WaitForRunAsync(HttpClient client, Guid runId, params RunStatus[] statuses) =>
        WaitForRunAsync(client, runId, r => statuses.Length == 0
            ? r.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted
            : statuses.Contains(r.Status));

    public static async Task<RunDto> WaitForRunAsync(HttpClient client, Guid runId, Func<RunDto, bool> condition)
    {
        RunDto? last = null;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var response = await client.GetAsync($"/api/runs/{runId}", Ct);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                last = await response.Content.ReadFromJsonAsync<RunDto>(OtomoJson.Options, Ct);
                if (last is not null && condition(last))
                {
                    return last;
                }
            }
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
            {
                throw new TimeoutException($"Run {runId} did not reach the expected state; last: {last?.Status} {last?.ErrorCode}");
            }
            await Task.Delay(20, Ct);
        }
    }

    public static async Task<EntriesPageDto> EntriesAsync(HttpClient client, Guid threadId, string query = "")
    {
        var response = await client.GetAsync($"/api/threads/{threadId}/entries{query}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<EntriesPageDto>(OtomoJson.Options, Ct))!;
    }

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }
            await Task.Delay(20, Ct);
        }
    }
}

/// <summary>A submission's response without mentions (<c>parseMentions</c> not sent), so it always names the host's run.</summary>
internal sealed record SubmittedRun(Guid SubmissionId, Guid RunId, bool AttachedToActiveRun);
