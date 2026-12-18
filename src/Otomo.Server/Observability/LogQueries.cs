using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Server.Api;

namespace Otomo.Server.Observability;

/// <summary>A stored log event (spec 18 §5.3). Message, exception and properties are untrusted text (D16).</summary>
public sealed record LogEventDto(
    long Id,
    DateTimeOffset Timestamp,
    LogLevelName Level,
    string Category,
    string Message,
    string? Exception,
    Guid? AgentId,
    Guid? RunId,
    Guid? SandboxId,
    string? TraceId,
    JsonElement? Properties);

/// <summary>The filters of <c>GET /api/logs</c>; <see cref="Level"/> is the lowest level shown.</summary>
public sealed record LogQuery(
    Guid? AgentId = null,
    Guid? RunId = null,
    Guid? SandboxId = null,
    LogLevelName? Level = null,
    string? Q = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null);

/// <summary>
/// Reads the database log (spec 18 OB-07): the current workspace's events and the server's own (no workspace), newest
/// first. Events are ordered by their ID, which follows the order they were logged in; the cursor is the last ID shown.
/// </summary>
public sealed class LogQueryService(OtomoDbContext db)
{
    public const int MaxSearchLength = 200;

    public async Task<CursorPage<LogEventDto>> ListAsync(LogQuery filter, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.From is { } from && filter.To is { } to && from > to)
        {
            throw OtomoException.Validation("invalid_range", "from must not be after to.");
        }
        var search = filter.Q?.Trim();
        if (search?.Length > MaxSearchLength)
        {
            throw OtomoException.Validation("invalid_query", $"q is longer than {MaxSearchLength} characters.");
        }

        // log_events is not a workspace entity (server events have no workspace), so the filter is explicit here.
        var workspaceId = db.CurrentWorkspaceId;
        var query = db.LogEvents.AsNoTracking().Where(e => e.WorkspaceId == workspaceId || e.WorkspaceId == null);
        if (filter.AgentId is { } agentId)
        {
            query = query.Where(e => e.AgentId == agentId);
        }
        if (filter.RunId is { } runId)
        {
            query = query.Where(e => e.RunId == runId);
        }
        if (filter.SandboxId is { } sandboxId)
        {
            query = query.Where(e => e.SandboxId == sandboxId);
        }
        if (filter.Level is { } level)
        {
            // Levels are stored as names, so "at least" is a set of names.
            var levels = Enum.GetValues<LogLevelName>().Where(l => l >= level).ToList();
            query = query.Where(e => levels.Contains(e.Level));
        }
        if (filter.From is { } since)
        {
            query = query.Where(e => e.Timestamp >= since);
        }
        if (filter.To is { } until)
        {
            query = query.Where(e => e.Timestamp <= until);
        }
        if (!string.IsNullOrEmpty(search))
        {
            var lower = search.ToLowerInvariant();
#pragma warning disable CA1862, CA1304, CA1311 // translated to SQL lower(); both providers, no culture
            query = query.Where(e => e.Message.ToLower().Contains(lower) || e.Category.ToLower().Contains(lower));
#pragma warning restore CA1862, CA1304, CA1311
        }
        if (page.After is { } after)
        {
            query = query.Where(e => e.Id < after.SortKey);
        }
        var rows = await query.OrderByDescending(e => e.Id).Take(page.Limit + 1).ToListAsync(ct);
        return page.ToPage(rows, e => new Cursor(e.Id, Guid.Empty), ToDto);
    }

    private static LogEventDto ToDto(Core.Entities.LogEvent e) => new(
        e.Id, e.Timestamp, e.Level, e.Category, e.Message, e.Exception, e.AgentId, e.RunId, e.SandboxId, e.TraceId,
        e.Properties is { } p ? Redacted(p) : null);

    /// <summary>The sink already dropped secret-named properties; dropping them again keeps rows written before that safe.</summary>
    private static JsonElement Redacted(JsonElement properties)
    {
        var node = LogRedaction.DropSecretProperties(JsonNode.Parse(properties.GetRawText()));
        return node is null ? properties : JsonSerializer.SerializeToElement(node);
    }
}
