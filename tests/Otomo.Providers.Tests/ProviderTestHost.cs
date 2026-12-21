using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Providers.Catalog;
using Otomo.Providers.Http;
using Otomo.Providers.Pipeline;
using Otomo.TestKit;

namespace Otomo.Providers.Tests;

/// <summary>The providers area wired as in the server, with in-memory stores and recorded HTTP.</summary>
public sealed class ProviderTestHost : IAsyncDisposable
{
    private readonly HttpMessageHandler _handler;

    private ProviderTestHost(HttpMessageHandler handler, Dictionary<string, string?> settings)
    {
        _handler = handler;
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddOtomoProviders(configuration);
        services.AddHttpClient(ProviderHttpClients.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => _handler)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<IProviderStore>(Store);
        services.AddSingleton<ISecretStore>(Secrets);
        services.RemoveAll<RetryDelay>();
        services.AddSingleton<RetryDelay>(Delays);
        Services = services.BuildServiceProvider();
    }

    public ReplayHttpMessageHandler Http => (ReplayHttpMessageHandler)_handler;
    public InMemoryProviderStore Store { get; } = new();
    public InMemorySecretStore Secrets { get; } = new();
    public RecordingRetryDelay Delays { get; } = new();
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
    public ServiceProvider Services { get; }

    public IModelClientFactory Factory => Services.GetRequiredService<IModelClientFactory>();

    public static ProviderTestHost Create(HttpMessageHandler? http = null, Dictionary<string, string?>? settings = null) =>
        new(http ?? new ReplayHttpMessageHandler(), settings ?? []);

    public static ProviderTestHost FromFixtures(string kind, params string[] names) => Create(ReplayHttpMessageHandler.FromFixtures(kind, names));

    public IModelCatalog Catalog() => Services.CreateScope().ServiceProvider.GetRequiredService<IModelCatalog>();

    public IProviderAdapter Adapter(ProviderKind kind) => Services.GetRequiredService<ProviderAdapters>().Get(kind);

    public async Task<ProviderConnection> AddConnectionAsync(ProviderKind kind, string? baseUrl = null, string? apiKey = "sk-test-key-1234567890")
    {
        var connection = new ProviderConnection
        {
            WorkspaceId = WellKnownIds.DefaultWorkspace,
            Name = kind.ToString(),
            Kind = kind,
            BaseUrl = baseUrl,
        };
        if (apiKey is not null)
        {
            connection.ApiKeySecretId = (await Secrets.CreateAsync($"PROVIDER_{kind}_API_KEY".ToUpperInvariant(), apiKey, SecretKind.ApiKey, null, default)).Id;
        }
        Store.Connections.Add(connection);
        return connection;
    }

    public void AddModel(Guid connectionId, string modelId, long? inputPrice = null, long? outputPrice = null, long? cachedPrice = null, bool reasoning = false) =>
        Store.Models.Add(new ModelInfo
        {
            ConnectionId = connectionId,
            ModelId = modelId,
            DisplayName = modelId,
            InputPricePerMTokMicroUsd = inputPrice,
            OutputPricePerMTokMicroUsd = outputPrice,
            CachedInputPricePerMTokMicroUsd = cachedPrice,
            SupportsReasoning = reasoning,
            SupportsTools = true,
        });

    public async Task<IChatClient> ChatAsync(ProviderConnection connection, string modelId, ModelCallContext? context = null) =>
        await Factory.GetChatClientAsync(new ModelRef(connection.Id, modelId), context ?? new ModelCallContext(ModelPurpose.Chat), default);

    public async ValueTask DisposeAsync() => await Services.DisposeAsync();
}

public sealed class RecordingRetryDelay() : RetryDelay(TimeProvider.System)
{
    public List<TimeSpan> Waits { get; } = [];

    public override Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        Waits.Add(delay);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryProviderStore : IProviderStore
{
    public List<ProviderConnection> Connections { get; } = [];
    public List<ModelInfo> Models { get; } = [];
    public List<UsageRecord> Usage { get; } = [];

    public Task<ProviderConnection?> GetConnectionAsync(Guid connectionId, CancellationToken ct) =>
        Task.FromResult(Connections.FirstOrDefault(c => c.Id == connectionId));

    public Task<IReadOnlyList<ProviderConnection>> ListEnabledConnectionsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderConnection>>(Connections.Where(c => c.Enabled).ToList());

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(ModelQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelInfo>>(ModelQueryFilter.Apply(Models.AsQueryable(), query).Select(Copy).ToList());

    public Task<ModelInfo?> GetModelAsync(ModelRef model, CancellationToken ct) =>
        Task.FromResult(Models.Where(m => m.ConnectionId == model.ConnectionId && m.ModelId == model.ModelId).Select(Copy).FirstOrDefault());

    public Task SaveModelsAsync(Guid connectionId, IReadOnlyCollection<ModelInfo> models, CancellationToken ct)
    {
        foreach (var model in models)
        {
            Models.RemoveAll(m => m.ConnectionId == model.ConnectionId && m.ModelId == model.ModelId);
            Models.Add(Copy(model));
        }
        return Task.CompletedTask;
    }

    public Task SaveBalanceAsync(Guid connectionId, ProviderBalance balance, CancellationToken ct)
    {
        if (Connections.FirstOrDefault(c => c.Id == connectionId) is { } connection)
        {
            connection.Balance = balance;
        }
        return Task.CompletedTask;
    }

    public Task AddUsageAsync(UsageRecord record, CancellationToken ct)
    {
        lock (Usage)
        {
            Usage.Add(record);
        }
        return Task.CompletedTask;
    }

    /// <summary>Like a database: callers get copies, not the stored rows.</summary>
    private static ModelInfo Copy(ModelInfo m) => new()
    {
        ConnectionId = m.ConnectionId,
        ModelId = m.ModelId,
        DisplayName = m.DisplayName,
        ContextWindow = m.ContextWindow,
        MaxOutputTokens = m.MaxOutputTokens,
        SupportsTools = m.SupportsTools,
        SupportsVision = m.SupportsVision,
        SupportsReasoning = m.SupportsReasoning,
        IsEmbedding = m.IsEmbedding,
        EmbeddingDimensions = m.EmbeddingDimensions,
        InputPricePerMTokMicroUsd = m.InputPricePerMTokMicroUsd,
        OutputPricePerMTokMicroUsd = m.OutputPricePerMTokMicroUsd,
        CachedInputPricePerMTokMicroUsd = m.CachedInputPricePerMTokMicroUsd,
        Source = m.Source,
        Hidden = m.Hidden,
        FetchedAt = m.FetchedAt,
    };
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<Guid, (Secret Secret, string Value)> _secrets = [];

    public List<string> RevealPurposes { get; } = [];

    public Task<Secret> CreateAsync(string name, string value, SecretKind kind, string? description, CancellationToken ct)
    {
        var secret = new Secret { Name = name, Kind = kind, Description = description, Hint = value.Length >= 12 ? value[^4..] : "" };
        _secrets[secret.Id] = (secret, value);
        return Task.FromResult(secret);
    }

    public Task UpdateValueAsync(Guid secretId, string value, CancellationToken ct)
    {
        _secrets[secretId] = (_secrets[secretId].Secret, value);
        return Task.CompletedTask;
    }

    public Task<string> RevealAsync(Guid secretId, string purpose, CancellationToken ct)
    {
        RevealPurposes.Add(purpose);
        return Task.FromResult(_secrets[secretId].Value);
    }

    public Task DeleteAsync(Guid secretId, CancellationToken ct)
    {
        _secrets.Remove(secretId);
        return Task.CompletedTask;
    }
}
