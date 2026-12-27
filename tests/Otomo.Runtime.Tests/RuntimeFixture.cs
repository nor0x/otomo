using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Projections;
using Otomo.TestKit;

namespace Otomo.Runtime.Tests;

/// <summary>
/// The runtime on an in-memory harness: a fake store, scripted models (<see cref="FakeChatClient"/>) and a fake clock.
/// Projections are recorded, and the ones that change threads are applied to the fake store.
/// </summary>
internal sealed class RuntimeFixture : IAsyncDisposable
{
    public static readonly Guid ConnectionId = Guid.Parse("01900000-0000-7000-8000-000000000001");
    public static readonly ModelRef Primary = new(ConnectionId, "primary-model");
    public static readonly ModelRef Fallback = new(ConnectionId, "fallback-model");

    private readonly ServiceProvider _services;

    public RuntimeFixture(Action<IServiceCollection>? configure = null, Action<RuntimeOptions>? options = null)
        : this(null, configure, options)
    {
    }

    private RuntimeFixture(RuntimeFixture? previous, Action<IServiceCollection>? configure, Action<RuntimeOptions>? options)
    {
        Clock = previous?.Clock ?? TestClock.Create();
        Store = previous?.Store ?? new();
        Models = previous?.Models ?? new();
        Projections = previous?.Projections ?? new();
        Storage = previous?.Storage ?? new InMemoryDurableStorage(Clock, ApplyProjections);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IDurableStorage>(Storage);
        services.AddSingleton<IRuntimeStore>(Store);
        services.AddSingleton<IModelClientFactory>(Models);
        services.AddSingleton<IModelCatalog>(Models);
        services.AddOtomoDurable(o =>
        {
            o.PollIntervalMs = 20;
            o.PhaseRetryDelays = [TimeSpan.FromMilliseconds(10)];
            o.AutoStart = false;
        });
        services.AddOtomoRuntime(options);
        // Approvals have their own tests (spec 15); the other runtime tests run every call.
        services.AddSingleton<IApprovalGate, AllowAllApprovalGate>();
        configure?.Invoke(services);
        _services = services.BuildServiceProvider();
        Harness = _services.GetRequiredService<DurableHarness>();
    }

    public FakeTimeProvider Clock { get; }
    public InMemoryDurableStorage Storage { get; }
    public DurableHarness Harness { get; }
    public FakeRuntimeStore Store { get; }
    public FakeModels Models { get; }
    public ConcurrentQueue<object> Projections { get; }
    public IServiceProvider Services => _services;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Task StartAsync() => Harness.ResumeAsync(Ct);

    /// <summary>
    /// Another process on the same storage, store, models and clock: for crash tests, after this fixture's harness died.
    /// Its own services come from <paramref name="configure"/>.
    /// </summary>
    public RuntimeFixture Restart(Action<IServiceCollection>? configure = null, Action<RuntimeOptions>? options = null) => new(this, configure, options);

    /// <summary>A native agent with the given config (primary model <see cref="Primary"/> unless set).</summary>
    public Agent CreateAgent(AgentConfig? config = null, string name = "Helper")
    {
        config ??= new AgentConfig();
        if (config.Model.Primary is null)
        {
            config = config with { Model = config.Model with { Primary = Primary } };
        }
        var agent = new Agent { Name = name, Slug = name.ToLowerInvariant(), HarnessKind = HarnessKind.Native };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = config, CreatedAt = Clock.GetUtcNow() };
        agent.CurrentVersionId = version.Id;
        Store.Agents[agent.Id] = agent;
        Store.Versions[version.Id] = version;
        return agent;
    }

    public AgentVersion NewVersion(Agent agent, AgentConfig config)
    {
        var number = Store.Versions.Values.Where(v => v.AgentId == agent.Id).Max(v => v.Number) + 1;
        var version = new AgentVersion { AgentId = agent.Id, Number = number, Config = config, CreatedAt = Clock.GetUtcNow() };
        Store.Versions[version.Id] = version;
        agent.CurrentVersionId = version.Id;
        return version;
    }

    public async Task<Guid> CreateThreadAsync(Agent agent, string title = "Test thread")
    {
        var thread = new AgentThread { AgentId = agent.Id, Title = title, CreatedAt = Clock.GetUtcNow() };
        Store.Threads[thread.Id] = thread;
        await Harness.CreateConversationAsync(thread.Id, null, Ct);
        return thread.Id;
    }

    public Task<SubmitResult> SubmitAsync(Guid threadId, string text, SubmissionMode mode = SubmissionMode.Steer, string? requestId = null, Guid? runId = null) =>
        Harness.SubmitAsync(threadId, new SubmissionRequest(
            requestId ?? Guid.NewGuid().ToString("N"),
            SubmissionTypes.UserMessage,
            new ThreadSubmission { Text = text, Mode = mode, RunId = runId ?? Guid.CreateVersion7() }.ToJson()), Ct);

    public async Task<TaskSnapshot> WaitForEndAsync(Guid taskId) =>
        await WaitForTaskAsync(taskId, t => t.Status.IsTerminal(), "to end");

    public async Task<TaskSnapshot> WaitForTaskAsync(Guid taskId, Func<TaskSnapshot, bool> condition, string what)
    {
        TaskSnapshot? last = null;
        await WaitUntilAsync(async () =>
        {
            last = await Harness.GetTaskAsync(taskId, Ct);
            return last is not null && condition(last);
        }, $"task {taskId} {what}", () => $"last: {last?.Status} {last?.Phase} {last?.Error}");
        return last!;
    }

    public async Task<IReadOnlyList<EntryRecord>> EntriesAsync(Guid threadId) => await Storage.ReadEntriesAsync(threadId, 0, 10_000, Ct);

    public async Task<T?> DocAsync<T>(Guid scope, string name) => await Harness.ReadStateDocAsync<T>(scope, name, Ct);

    public IEnumerable<T> Projected<T>() => Projections.OfType<T>();

    public async Task<IReadOnlyList<OutboxRecord>> EventsAsync() => await Storage.ReadOutboxAsync(0, 100_000, Ct);

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, Func<string>? describe = null, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Timed out waiting for {what}. {describe?.Invoke()}");
            }
            await Task.Delay(10, Ct);
        }
    }

    public static Task WaitUntilAsync(Func<bool> condition, string what) => WaitUntilAsync(() => Task.FromResult(condition()), what);

    private void ApplyProjections(IReadOnlyList<object> changes)
    {
        foreach (var change in changes)
        {
            switch (change)
            {
                case ThreadTitleGenerated t when Store.Threads.TryGetValue(t.ThreadId, out var thread) && thread.Title == "":
                    thread.Title = t.Title;
                    break;
                case ThreadActivity a when Store.Threads.TryGetValue(a.ThreadId, out var thread):
                    thread.LastEntryAt = a.At;
                    break;
                case ExternalSessionSaved e when Store.Threads.TryGetValue(e.ThreadId, out var thread):
                    thread.ExternalSessionId = e.SessionId;
                    break;
                case InputRequestCreated c:
                    Store.InputRequests[c.InputRequestId] = new InputRequest
                    {
                        Id = c.InputRequestId,
                        AgentId = c.AgentId,
                        ThreadId = c.ThreadId,
                        RunId = c.RunId,
                        ToolCallId = c.ToolCallId,
                        Kind = c.Kind,
                        Status = InputRequestStatus.Pending,
                        Payload = c.Payload,
                        CreatedAt = Clock.GetUtcNow(),
                        ExpiresAt = c.ExpiresAt,
                        DurableTaskId = c.DurableTaskId,
                    };
                    break;
                case InputRequestResolved r when Store.InputRequests.TryGetValue(r.InputRequestId, out var request) && request.Status == InputRequestStatus.Pending:
                    request.Status = r.Status;
                    request.Response = r.Response;
                    request.AnsweredByUserId = r.AnsweredByUserId;
                    request.AnsweredAt = r.At;
                    break;
            }
            // Recorded after it is applied, so a test that waits for a projection sees its effect on the store.
            Projections.Enqueue(change);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        await _services.DisposeAsync();
    }
}

internal sealed class FakeRuntimeStore : IRuntimeStore
{
    public ConcurrentDictionary<Guid, Agent> Agents { get; } = new();
    public ConcurrentDictionary<Guid, AgentVersion> Versions { get; } = new();
    public ConcurrentDictionary<Guid, AgentThread> Threads { get; } = new();
    public Workspace Workspace { get; set; } = new() { Name = "Test workspace" };
    public Dictionary<Guid, string> UserNames { get; } = [];

    public Task<Agent?> GetAgentAsync(Guid agentId, CancellationToken ct) => Task.FromResult(Agents.GetValueOrDefault(agentId));

    public Task<AgentVersion?> GetAgentVersionAsync(Guid versionId, CancellationToken ct) => Task.FromResult(Versions.GetValueOrDefault(versionId));

    public Task<AgentThread?> GetThreadAsync(Guid threadId, CancellationToken ct) => Task.FromResult(Threads.GetValueOrDefault(threadId));

    public Task<Workspace?> GetWorkspaceAsync(CancellationToken ct) => Task.FromResult<Workspace?>(Workspace);

    public Task<string?> GetUserNameAsync(Guid? userId, CancellationToken ct) =>
        Task.FromResult(userId is { } id ? UserNames.GetValueOrDefault(id) : null);

    public Task<IReadOnlyList<KnowledgeBase>> GetKnowledgeBasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KnowledgeBase>>([]);

    public ConcurrentDictionary<Guid, KnowledgeDocument> KnowledgeDocuments { get; } = new();

    public Task<IReadOnlyList<KnowledgeDocument>> ListKnowledgeDocumentsAsync(Guid knowledgeBaseId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KnowledgeDocument>>([.. KnowledgeDocuments.Values.Where(d => d.KnowledgeBaseId == knowledgeBaseId).OrderBy(d => d.CreatedAt)]);

    public Task<KnowledgeDocument?> GetKnowledgeDocumentAsync(Guid documentId, CancellationToken ct) =>
        Task.FromResult(KnowledgeDocuments.GetValueOrDefault(documentId));

    public ConcurrentDictionary<Guid, Skill> Skills { get; } = new();

    public Task<IReadOnlyList<Skill>> GetSkillsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Skill>>([.. Skills.Values.Where(s => ids.Contains(s.Id) && s.Enabled).OrderBy(s => s.Name, StringComparer.Ordinal)]);

    public Task<OutputType?> GetOutputTypeAsync(Guid id, CancellationToken ct) => Task.FromResult<OutputType?>(null);

    public ConcurrentDictionary<Guid, McpServer> McpServers { get; } = new();

    public Task<IReadOnlyList<McpServer>> GetMcpServersAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<McpServer>>([.. McpServers.Values.Where(s => ids.Contains(s.Id)).OrderBy(s => s.Name, StringComparer.Ordinal)]);

    public ConcurrentDictionary<Guid, InputRequest> InputRequests { get; } = new();

    public Task<InputRequest?> GetInputRequestAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(InputRequests.TryGetValue(id, out var r) ? Copy(r) : null);

    public Task<IReadOnlyList<Agent>> GetAgentsBySlugsAsync(IReadOnlyCollection<string> slugs, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Agent>>([.. Agents.Values.Where(a => slugs.Contains(a.Slug))]);

    public Task<IReadOnlyList<Agent>> GetAgentsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Agent>>([.. Agents.Values.Where(a => agentIds.Contains(a.Id))]);

    public Task<IReadOnlyList<Agent>> GetColleaguesAsync(Guid exceptAgentId, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Agent>>([.. Agents.Values
            .Where(a => a.Id != exceptAgentId && a.Enabled && a.ArchivedAt is null && a.HarnessKind == HarnessKind.Native)
            .OrderBy(a => a.Slug, StringComparer.Ordinal).Take(limit)]);

    public ConcurrentDictionary<Guid, Run> Runs { get; } = new();

    public Task<Run?> GetRunAsync(Guid runId, CancellationToken ct) => Task.FromResult(Runs.GetValueOrDefault(runId));

    public ConcurrentDictionary<(Guid ThreadId, Guid AgentId), ThreadGuest> Guests { get; } = new();

    public Task<IReadOnlyList<ThreadGuest>> GetThreadGuestsAsync(Guid threadId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ThreadGuest>>([.. Guests.Values.Where(g => g.ThreadId == threadId)]);

    private static InputRequest Copy(InputRequest r) => new()
    {
        Id = r.Id,
        AgentId = r.AgentId,
        ThreadId = r.ThreadId,
        RunId = r.RunId,
        ToolCallId = r.ToolCallId,
        Kind = r.Kind,
        Status = r.Status,
        Payload = r.Payload,
        Response = r.Response,
        AnsweredByUserId = r.AnsweredByUserId,
        CreatedAt = r.CreatedAt,
        ExpiresAt = r.ExpiresAt,
        AnsweredAt = r.AnsweredAt,
        DurableTaskId = r.DurableTaskId,
    };
}

/// <summary>Scripted chat clients per model ID, and their catalog entries.</summary>
internal sealed class FakeModels : IModelClientFactory, IModelCatalog
{
    public ConcurrentDictionary<string, FakeChatClient> Clients { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, ModelInfo> Infos { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<(ModelRef Model, ModelCallContext Context)> Calls { get; } = new();

    /// <summary>The scripted client of a model, created on first use.</summary>
    public FakeChatClient For(ModelRef model) => Clients.GetOrAdd(model.ModelId, id => new FakeChatClient { ModelId = id });

    public FakeChatClient Script(ModelRef model, params ScriptedTurn[] turns) => For(model).Enqueue(turns);

    /// <summary>Clients that replace the scripted one of a model (e.g. one that blocks mid-stream).</summary>
    public ConcurrentDictionary<string, IChatClient> Overrides { get; } = new(StringComparer.Ordinal);

    public ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct)
    {
        Calls.Enqueue((model, context));
        return ValueTask.FromResult(Overrides.GetValueOrDefault(model.ModelId) ?? For(model));
    }

    public ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
        throw new NotSupportedException();

    public void Evict(Guid connectionId)
    {
    }

    public Task<IReadOnlyList<ModelInfo>> ListAsync(ModelQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelInfo>>([.. Infos.Values]);

    public Task<ModelInfo?> GetAsync(ModelRef model, CancellationToken ct) =>
        Task.FromResult<ModelInfo?>(Infos.GetValueOrDefault(model.ModelId) ?? new ModelInfo { ConnectionId = model.ConnectionId, ModelId = model.ModelId, SupportsTools = true });

    public Task<RefreshResult> RefreshAsync(Guid connectionId, CancellationToken ct) => Task.FromResult(new RefreshResult(0, 0, 0));
}

/// <summary>Short-hands for scripted turns.</summary>
internal static class Turns
{
    public static ScriptedTurn Text(params string[] chunks) =>
        new() { Text = chunks, Usage = new ScriptedUsage(100, 10) };

    public static ScriptedTurn Tools(params (string Name, object Args)[] calls) => new()
    {
        ToolCalls = [.. calls.Select((c, i) => new ScriptedToolCall(c.Name, JsonSerializer.SerializeToElement(c.Args), $"call_{i + 1}"))],
        Usage = new ScriptedUsage(100, 10),
    };

    public static ScriptedTurn Error(ModelCallErrorKind kind) => new() { Error = new ScriptedError(kind) };
}

internal static class EntryExtensions
{
    public static T Payload<T>(this EntryRecord entry) => EntryJson.Read<T>(entry.Payload)!;

    public static IEnumerable<EntryRecord> OfType(this IEnumerable<EntryRecord> entries, string type) => entries.Where(e => e.Type == type);

    public static string Texts(this FakeChatRequest request) =>
        string.Join("\n---\n", request.Messages.Select(m => $"{m.Role}: {string.Join(" | ", m.Contents.Select(Render))}"));

    private static string Render(AIContent content) => content switch
    {
        TextContent t => t.Text,
        FunctionCallContent c => $"call {c.Name}",
        FunctionResultContent r => $"result {r.Result}",
        _ => content.GetType().Name,
    };
}
