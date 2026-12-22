using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.References;
using Otomo.Providers;
using Otomo.Providers.Catalog;
using Otomo.Providers.Pipeline;
using Otomo.Server.Api;
using Otomo.Server.Observability;

namespace Otomo.Server.Endpoints;

public sealed record ProviderConnectionDto(
    Guid Id,
    string Name,
    ProviderKind Kind,
    string? BaseUrl,
    bool HasApiKey,
    string? ApiKeyHint,
    IReadOnlyList<string> ExtraHeaderNames,
    bool Enabled,
    DateTimeOffset? LastTestedAt,
    string? LastTestError,
    int ModelCount,
    UsagePeriodsDto Usage,
    ProviderBalance? Balance = null);

/// <summary>
/// Create or update a connection. On update, a null <c>apiKey</c> keeps the stored key and an empty one removes it;
/// null <c>extraHeaders</c> keep the stored headers (their values are never returned).
/// </summary>
public sealed record ProviderConnectionRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    ProviderKind Kind,
    [property: StringLength(500)] string? BaseUrl = null,
    [property: StringLength(4000)] string? ApiKey = null,
    Dictionary<string, string>? ExtraHeaders = null,
    bool? Enabled = null);

public sealed record ProviderTestRequest([property: StringLength(200)] string? ModelId = null);

public sealed record ProviderTestResult(bool Ok, long LatencyMs, string? Error, int ModelsFound);

public sealed record ModelInfoDto(
    Guid ConnectionId,
    string ModelId,
    string DisplayName,
    int? ContextWindow,
    int? MaxOutputTokens,
    bool SupportsTools,
    bool SupportsVision,
    bool SupportsReasoning,
    bool IsEmbedding,
    int? EmbeddingDimensions,
    decimal? InputPricePerMTokUsd,
    decimal? OutputPricePerMTokUsd,
    decimal? CachedInputPricePerMTokUsd,
    ModelInfoSource Source,
    bool Hidden,
    DateTimeOffset FetchedAt);

/// <summary>Manual overrides; null fields keep their value. Saving makes the model's source <c>Manual</c>.</summary>
public sealed record ModelOverrideRequest(
    [property: StringLength(200)] string? DisplayName = null,
    [property: Range(1, int.MaxValue)] int? ContextWindow = null,
    [property: Range(1, int.MaxValue)] int? MaxOutputTokens = null,
    bool? SupportsTools = null,
    bool? SupportsVision = null,
    bool? SupportsReasoning = null,
    bool? IsEmbedding = null,
    [property: Range(1, 100_000)] int? EmbeddingDimensions = null,
    [property: Range(0, 1_000_000)] decimal? InputPricePerMTokUsd = null,
    [property: Range(0, 1_000_000)] decimal? OutputPricePerMTokUsd = null,
    [property: Range(0, 1_000_000)] decimal? CachedInputPricePerMTokUsd = null,
    bool? Hidden = null);

/// <summary>Model provider connections and the model catalog (spec 04 §5.3).</summary>
internal static class ProviderEndpoints
{
    public static void MapProviderEndpoints(this IEndpointRouteBuilder app)
    {
        var providers = app.MapGroup("/api/providers").WithTags("Providers");
        providers.MapGet("", ListAsync).WithName("Providers_List");
        providers.MapGet("/{id:guid}", GetAsync).WithName("Providers_Get").ProducesProblem(StatusCodes.Status404NotFound);
        providers.MapPost("", CreateAsync).WithValidation().WithName("Providers_Create").ProducesProblem(StatusCodes.Status400BadRequest);
        providers.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("Providers_Update")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        providers.MapDelete("/{id:guid}", DeleteAsync).WithName("Providers_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        providers.MapPost("/{id:guid}/test", TestAsync).WithValidation().WithName("Providers_Test").ProducesProblem(StatusCodes.Status404NotFound);
        providers.MapPost("/{id:guid}/refresh-models", RefreshAsync).WithName("Providers_RefreshModels")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status502BadGateway);

        var models = app.MapGroup("/api/models").WithTags("Models");
        models.MapGet("", ListModelsAsync).WithName("Models_List").ProducesProblem(StatusCodes.Status400BadRequest);
        // Model IDs may contain slashes (OpenRouter: "anthropic/claude-sonnet-4.5").
        models.MapPut("/{connectionId:guid}/{**modelId}", UpdateModelAsync).WithValidation().WithName("Models_Update")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Ok<List<ProviderConnectionDto>>> ListAsync(OtomoDbContext db, UsageTotalsCache usageTotals, CancellationToken ct)
    {
        var connections = await db.ProviderConnections.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
        var dtos = new List<ProviderConnectionDto>();
        foreach (var connection in connections)
        {
            dtos.Add(await ToDtoAsync(db, connection, usageTotals, ct));
        }
        return TypedResults.Ok(dtos);
    }

    private static async Task<Ok<ProviderConnectionDto>> GetAsync(Guid id, HttpResponse response, OtomoDbContext db, UsageTotalsCache usageTotals, CancellationToken ct)
    {
        var connection = await FindAsync(db, id, tracking: false, ct);
        ETags.Set(response, connection.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, connection, usageTotals, ct));
    }

    private static async Task<Created<ProviderConnectionDto>> CreateAsync(
        ProviderConnectionRequest request, HttpResponse response, OtomoDbContext db, ISecretStore secrets, ProviderAdapters adapters,
        IModelCatalog catalog, ILoggerFactory loggers, UsageTotalsCache usageTotals, CancellationToken ct)
    {
        Validate(request, adapters);
        var connection = new ProviderConnection
        {
            Name = request.Name.Trim(),
            Kind = request.Kind,
            BaseUrl = NormalizeBaseUrl(request.BaseUrl),
            ExtraHeaders = request.ExtraHeaders ?? [],
            Enabled = request.Enabled ?? true,
        };
        if (!string.IsNullOrEmpty(request.ApiKey))
        {
            connection.ApiKeySecretId = (await secrets.CreateAsync(await SecretNameAsync(db, connection.Name, ct), request.ApiKey, SecretKind.ApiKey,
                $"API key of the model provider connection {connection.Name}", ct)).Id;
        }
        db.ProviderConnections.Add(connection);
        await db.SaveChangesAsync(ct);

        // Discover models right away (spec 04 §6.4); a failure leaves the connection in place for the user to fix.
        try
        {
            await catalog.RefreshAsync(connection.Id, ct);
        }
        catch (OtomoException ex)
        {
            loggers.CreateLogger(typeof(ProviderEndpoints)).LogInformation(ex, "Model discovery failed for new connection {ConnectionId}", connection.Id);
        }
        ETags.Set(response, connection.ConcurrencyStamp);
        return TypedResults.Created($"/api/providers/{connection.Id}", await ToDtoAsync(db, connection, usageTotals, ct));
    }

    private static async Task<Ok<ProviderConnectionDto>> UpdateAsync(
        Guid id, ProviderConnectionRequest request, HttpRequest http, HttpResponse response, OtomoDbContext db, ISecretStore secrets,
        ProviderAdapters adapters, IModelClientFactory clients, UsageTotalsCache usageTotals, CancellationToken ct)
    {
        var connection = await FindAsync(db, id, tracking: true, ct);
        ETags.RequireIfMatch(http, connection.ConcurrencyStamp);
        if (request.Kind != connection.Kind)
        {
            throw OtomoException.Validation("kind_immutable", "The provider kind of a connection cannot change. Create a new connection instead.");
        }
        Validate(request, adapters);
        connection.Name = request.Name.Trim();
        connection.BaseUrl = NormalizeBaseUrl(request.BaseUrl);
        connection.ExtraHeaders = request.ExtraHeaders ?? connection.ExtraHeaders;
        connection.Enabled = request.Enabled ?? connection.Enabled;

        Guid? secretToDelete = null;
        if (request.ApiKey is { Length: > 0 } apiKey)
        {
            if (connection.ApiKeySecretId is { } secretId)
            {
                await secrets.UpdateValueAsync(secretId, apiKey, ct);
            }
            else
            {
                connection.ApiKeySecretId = (await secrets.CreateAsync(await SecretNameAsync(db, connection.Name, ct), apiKey, SecretKind.ApiKey,
                    $"API key of the model provider connection {connection.Name}", ct)).Id;
            }
        }
        else if (request.ApiKey is "" && connection.ApiKeySecretId is { } removed)
        {
            connection.ApiKeySecretId = null;
            secretToDelete = removed;
        }
        // Always a new stamp: the key may have changed without any column of the connection changing.
        db.Entry(connection).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);
        if (secretToDelete is { } secret)
        {
            await secrets.DeleteAsync(secret, ct);
        }
        clients.Evict(connection.Id);
        ETags.Set(response, connection.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, connection, usageTotals, ct));
    }

    private static async Task<NoContent> DeleteAsync(
        Guid id, OtomoDbContext db, ReferenceGuard references, ISecretStore secrets, IModelClientFactory clients, CancellationToken ct)
    {
        var connection = await FindAsync(db, id, tracking: true, ct);
        var usages = (await references.FindAgentsReferencingAsync(ReferencedKind.ProviderConnection, id, ct)).Select(n => $"agent {n}").ToList();
        var knowledgeBases = await db.KnowledgeBases.AsNoTracking().ToListAsync(ct);
        usages.AddRange(knowledgeBases
            .Where(k => k.EmbeddingModel.ConnectionId == id || k.PendingEmbeddingModel?.ConnectionId == id || k.GraphExtraction.Model?.ConnectionId == id)
            .Select(k => $"knowledge base {k.Name}"));
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.CurrentWorkspaceId, ct);
        if (workspace?.Settings.DefaultModel?.ConnectionId == id)
        {
            usages.Add("the workspace default model");
        }
        if (workspace?.Settings.SmallTaskModel?.ConnectionId == id)
        {
            usages.Add("the workspace small task model");
        }
        if (workspace?.Settings.DefaultEmbeddingModel?.ConnectionId == id)
        {
            usages.Add("the workspace default embedding model");
        }
        if (workspace?.Settings.Speech.HostedModel?.ConnectionId == id)
        {
            usages.Add("voice input");
        }
        if (usages.Count > 0)
        {
            var error = OtomoException.Conflict("in_use", $"This provider connection is used by: {string.Join(", ", usages)}.");
            error.Details["usedBy"] = usages;
            throw error;
        }
        var secretId = connection.ApiKeySecretId;
        db.ProviderConnections.Remove(connection);
        await db.SaveChangesAsync(ct);
        if (secretId is { } secret)
        {
            await secrets.DeleteAsync(secret, ct);
        }
        clients.Evict(id);
        return TypedResults.NoContent();
    }

    /// <summary>Lists the provider's models and, with <c>modelId</c>, sends a 1-token completion (spec 04 §5.3).</summary>
    private static async Task<Ok<ProviderTestResult>> TestAsync(
        Guid id, ProviderTestRequest? request, OtomoDbContext db, ProviderAdapters adapters, ProviderSecrets keys, IModelClientFactory clients,
        TimeProvider time, CancellationToken ct)
    {
        var connection = await FindAsync(db, id, tracking: false, ct);
        var adapter = adapters.Get(connection.Kind);
        var started = Stopwatch.GetTimestamp();
        string? error = null;
        var modelsFound = 0;
        try
        {
            var apiKey = await keys.RevealApiKeyAsync(connection, ct);
            try
            {
                modelsFound = (await adapter.DiscoverModelsAsync(connection, apiKey, ct)).Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OtomoException)
            {
                throw adapter.Classify(ex);
            }
            // The key's credit (spec 28 §6.10); a failed read does not fail the test.
            try
            {
                if (await adapter.ReadBalanceAsync(connection, apiKey, time.GetUtcNow(), ct) is { } balance)
                {
                    await db.ProviderConnections.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Balance, balance), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Shown as before; the test result is about discovery and the model call.
            }
            if (!string.IsNullOrWhiteSpace(request?.ModelId))
            {
                if (!connection.Enabled)
                {
                    throw OtomoException.Conflict("provider_disabled", "Enable the connection to test a model.");
                }
                var chat = await clients.GetChatClientAsync(new ModelRef(id, request.ModelId), new ModelCallContext(ModelPurpose.Chat), ct);
                await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Reply with OK.")], new ChatOptions { MaxOutputTokens = 1 }, ct);
            }
        }
        catch (OtomoException ex)
        {
            error = ex.Message;
        }
        var latency = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // A direct update: recording the test must not change the connection's ETag under an open edit dialog.
        var now = time.GetUtcNow();
        await db.ProviderConnections.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastTestedAt, now).SetProperty(c => c.LastTestError, error), ct);
        return TypedResults.Ok(new ProviderTestResult(error is null, latency, error, modelsFound));
    }

    private static async Task<Ok<RefreshResult>> RefreshAsync(Guid id, OtomoDbContext db, IModelCatalog catalog, IModelClientFactory clients, CancellationToken ct)
    {
        await FindAsync(db, id, tracking: false, ct);
        var result = await catalog.RefreshAsync(id, ct);
        clients.Evict(id);
        return TypedResults.Ok(result);
    }

    private static async Task<Ok<List<ModelInfoDto>>> ListModelsAsync(
        IModelCatalog catalog, Guid? connectionId, string? capability, bool? includeHidden, CancellationToken ct)
    {
        ModelCapability? parsed = null;
        if (!string.IsNullOrEmpty(capability))
        {
            parsed = Enum.TryParse<ModelCapability>(capability, ignoreCase: true, out var value)
                ? value
                : throw OtomoException.Validation("invalid_capability", "capability must be tools, vision, reasoning or embedding.");
        }
        var models = await catalog.ListAsync(new ModelQuery(connectionId, parsed, includeHidden ?? false), ct);
        return TypedResults.Ok(models.Select(ToDto).ToList());
    }

    private static async Task<Ok<ModelInfoDto>> UpdateModelAsync(
        Guid connectionId, string modelId, ModelOverrideRequest request, OtomoDbContext db, IModelClientFactory clients, TimeProvider time,
        CancellationToken ct)
    {
        await FindAsync(db, connectionId, tracking: false, ct);
        modelId = Uri.UnescapeDataString(modelId);
        if (modelId.Length is 0 or > 200)
        {
            throw OtomoException.Validation("invalid_model_id", "The model ID must have 1 to 200 characters.");
        }
        var model = await db.ModelInfos.FirstOrDefaultAsync(m => m.ConnectionId == connectionId && m.ModelId == modelId, ct);
        if (model is null)
        {
            // Lets users add models that discovery cannot list (for example servers without a /models endpoint).
            model = new ModelInfo { ConnectionId = connectionId, ModelId = modelId, DisplayName = modelId, FetchedAt = time.GetUtcNow() };
            db.ModelInfos.Add(model);
        }
        model.Source = ModelInfoSource.Manual;
        model.DisplayName = request.DisplayName?.Trim() is { Length: > 0 } name ? name : model.DisplayName;
        model.ContextWindow = request.ContextWindow ?? model.ContextWindow;
        model.MaxOutputTokens = request.MaxOutputTokens ?? model.MaxOutputTokens;
        model.SupportsTools = request.SupportsTools ?? model.SupportsTools;
        model.SupportsVision = request.SupportsVision ?? model.SupportsVision;
        model.SupportsReasoning = request.SupportsReasoning ?? model.SupportsReasoning;
        model.IsEmbedding = request.IsEmbedding ?? model.IsEmbedding;
        model.EmbeddingDimensions = request.EmbeddingDimensions ?? model.EmbeddingDimensions;
        model.InputPricePerMTokMicroUsd = ToMicro(request.InputPricePerMTokUsd) ?? model.InputPricePerMTokMicroUsd;
        model.OutputPricePerMTokMicroUsd = ToMicro(request.OutputPricePerMTokUsd) ?? model.OutputPricePerMTokMicroUsd;
        model.CachedInputPricePerMTokMicroUsd = ToMicro(request.CachedInputPricePerMTokUsd) ?? model.CachedInputPricePerMTokMicroUsd;
        model.Hidden = request.Hidden ?? model.Hidden;
        await db.SaveChangesAsync(ct);
        clients.Evict(connectionId); // capabilities such as reasoning shape the cached client
        return TypedResults.Ok(ToDto(model));
    }

    private static void Validate(ProviderConnectionRequest request, ProviderAdapters adapters)
    {
        if (!adapters.IsAvailable(request.Kind))
        {
            // Includes Fake while Otomo:Testing:EnableFakeProvider is off (spec 04 §10).
            throw OtomoException.Validation("provider_kind_unavailable", $"The provider kind {request.Kind} is not available on this server.");
        }
        var baseUrl = NormalizeBaseUrl(request.BaseUrl);
        if (baseUrl is null && request.Kind is ProviderKind.OpenAICompatible or ProviderKind.Ollama)
        {
            throw OtomoException.Validation("base_url_required", "This provider kind needs a base URL.");
        }
        if (baseUrl is not null && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            throw OtomoException.Validation("invalid_base_url", "The base URL must be an absolute http or https URL.");
        }
        if (request.ExtraHeaders is { } headers && headers.Keys.Any(k => string.IsNullOrWhiteSpace(k) || k.Any(c => c <= ' ' || c == ':')))
        {
            throw OtomoException.Validation("invalid_header", "Header names must not be empty or contain spaces or colons.");
        }
    }

    private static string? NormalizeBaseUrl(string? baseUrl) => string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim().TrimEnd('/');

    private static async Task<ProviderConnection> FindAsync(OtomoDbContext db, Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.ProviderConnections : db.ProviderConnections.AsNoTracking();
        return await query.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw OtomoException.NotFound("provider_not_found", "The provider connection does not exist.");
    }

    /// <summary><c>PROVIDER_&lt;SLUG&gt;_API_KEY</c>, with a number appended if taken.</summary>
    private static async Task<string> SecretNameAsync(OtomoDbContext db, string connectionName, CancellationToken ct)
    {
        var slug = new StringBuilder();
        foreach (var c in connectionName.ToUpperInvariant())
        {
            slug.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }
        var core = string.Join('_', slug.ToString().Split('_', StringSplitOptions.RemoveEmptyEntries));
        core = core.Length == 0 ? "CONNECTION" : core[..Math.Min(core.Length, 70)];
        var name = $"PROVIDER_{core}_API_KEY";
        for (var i = 2; await db.Secrets.AnyAsync(s => s.Name == name, ct); i++)
        {
            name = $"PROVIDER_{core}_{i}_API_KEY";
        }
        return name;
    }

    private static async Task<ProviderConnectionDto> ToDtoAsync(OtomoDbContext db, ProviderConnection c, UsageTotalsCache usageTotals, CancellationToken ct)
    {
        string? hint = null;
        if (c.ApiKeySecretId is { } secretId)
        {
            hint = await db.Secrets.AsNoTracking().Where(s => s.Id == secretId).Select(s => s.Hint).FirstOrDefaultAsync(ct);
        }
        var modelCount = await db.ModelInfos.CountAsync(m => m.ConnectionId == c.Id && !m.Hidden, ct);
        return new ProviderConnectionDto(c.Id, c.Name, c.Kind, c.BaseUrl, c.ApiKeySecretId is not null, string.IsNullOrEmpty(hint) ? null : hint,
            c.ExtraHeaders.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList(), c.Enabled, c.LastTestedAt, c.LastTestError, modelCount,
            (await usageTotals.GetAsync(db, ct)).OfConnection(c.Id), c.Balance);
    }

    private static ModelInfoDto ToDto(ModelInfo m) => new(
        m.ConnectionId, m.ModelId, m.DisplayName, m.ContextWindow, m.MaxOutputTokens, m.SupportsTools, m.SupportsVision, m.SupportsReasoning,
        m.IsEmbedding, m.EmbeddingDimensions, ToUsd(m.InputPricePerMTokMicroUsd), ToUsd(m.OutputPricePerMTokMicroUsd),
        ToUsd(m.CachedInputPricePerMTokMicroUsd), m.Source, m.Hidden, m.FetchedAt);

    private static decimal? ToUsd(long? micro) => micro is { } value ? value / 1_000_000m : null;

    private static long? ToMicro(decimal? usd) => usd is { } value ? UsageCost.ToMicroUsd(value) : null;
}
