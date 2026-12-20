using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Providers;

namespace Otomo.Server.Providers;

/// <summary><see cref="IProviderStore"/> on <see cref="OtomoDbContext"/> (workspace-filtered). Scoped.</summary>
internal sealed class EfProviderStore(OtomoDbContext db) : IProviderStore
{
    public Task<ProviderConnection?> GetConnectionAsync(Guid connectionId, CancellationToken ct) =>
        db.ProviderConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == connectionId, ct);

    public async Task<IReadOnlyList<ProviderConnection>> ListEnabledConnectionsAsync(CancellationToken ct) =>
        await db.ProviderConnections.AsNoTracking().Where(c => c.Enabled).OrderBy(c => c.Name).ToListAsync(ct);

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(ModelQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        // ModelInfo has no WorkspaceId: scope it through the (workspace-filtered) connections.
        var connections = db.ProviderConnections.Where(c => query.ConnectionId != null || c.Enabled).Select(c => c.Id);
        var models = ModelQueryFilter.Apply(db.ModelInfos.AsNoTracking().Where(m => connections.Contains(m.ConnectionId)), query);
        return await models.OrderBy(m => m.ConnectionId).ThenBy(m => m.ModelId).ToListAsync(ct);
    }

    public Task<ModelInfo?> GetModelAsync(ModelRef model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        return db.ModelInfos.AsNoTracking()
            .Where(m => m.ConnectionId == model.ConnectionId && m.ModelId == model.ModelId)
            .Where(m => db.ProviderConnections.Any(c => c.Id == m.ConnectionId))
            .FirstOrDefaultAsync(ct);
    }

    public async Task SaveBalanceAsync(Guid connectionId, ProviderBalance balance, CancellationToken ct) =>
        await db.ProviderConnections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(u => u.SetProperty(c => c.Balance, balance), ct);

    public async Task SaveModelsAsync(Guid connectionId, IReadOnlyCollection<ModelInfo> models, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (!await db.ProviderConnections.AnyAsync(c => c.Id == connectionId, ct))
        {
            throw OtomoException.NotFound("provider_not_found", "The provider connection does not exist.");
        }
        var ids = models.Select(m => m.ModelId).ToList();
        var existing = await db.ModelInfos.Where(m => m.ConnectionId == connectionId && ids.Contains(m.ModelId))
            .ToDictionaryAsync(m => m.ModelId, StringComparer.Ordinal, ct);
        foreach (var model in models)
        {
            if (model.ConnectionId != connectionId)
            {
                throw new ArgumentException("All models must belong to the connection.", nameof(models));
            }
            if (existing.TryGetValue(model.ModelId, out var row))
            {
                db.Entry(row).CurrentValues.SetValues(model);
            }
            else
            {
                db.ModelInfos.Add(model);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task AddUsageAsync(UsageRecord record, CancellationToken ct)
    {
        db.UsageRecords.Add(record);
        await db.SaveChangesAsync(ct);
    }
}
