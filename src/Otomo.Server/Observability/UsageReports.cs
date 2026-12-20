using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;

namespace Otomo.Server.Observability;

/// <summary>
/// What usage rows are grouped (or split) by (spec 18 §5.3). <c>Source</c>: the provider connection or CLI account that
/// paid for the usage (spec 28 §5.1).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UsageGroupBy>))]
public enum UsageGroupBy { Day, Agent, Model, Purpose, Source }

/// <summary>
/// One row of a usage report. <c>Key</c> is the local date (<c>yyyy-MM-dd</c> in the workspace's time zone), the agent
/// ID, the model ID, the purpose or the source (<c>connection:&lt;id&gt;</c>, <c>cli-account:&lt;id&gt;</c>); <c>none</c> for
/// usage without an agent or source. <c>Series</c> is the same for the split. <c>Label</c> is the agent's name, the model's
/// display name or the connection's or account's name where known. <c>ValueUsd</c> is subscription usage at API prices
/// (spec 28 §6.9); <c>CostUsd</c> is spend.
/// </summary>
public sealed record UsageRowDto(
    string Key,
    string? Label,
    string? Series,
    string? SeriesLabel,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    decimal CostUsd,
    int Calls,
    decimal ValueUsd = 0);

/// <summary>A usage report over <c>[from, to)</c>; day keys use <c>TimeZone</c>.</summary>
public sealed record UsageReportDto(DateTimeOffset From, DateTimeOffset To, UsageGroupBy GroupBy, UsageGroupBy? SplitBy, string TimeZone, IReadOnlyList<UsageRowDto> Rows, Guid? AgentId = null);

public sealed record UsageTotalsDto(DateTimeOffset From, long InputTokens, long OutputTokens, long CachedInputTokens, decimal CostUsd, int Calls, decimal ValueUsd = 0);

/// <summary>Usage of one connection or CLI account (spec 28 §5.1): today, the last 7 and the last 30 days.</summary>
public sealed record UsagePeriodsDto(UsageTotalsDto Today, UsageTotalsDto Last7Days, UsageTotalsDto Last30Days);

/// <summary>Today, the last 7 and 30 days (each ending now, starting at a local midnight) and the top agents of the last 30 days.</summary>
public sealed record UsageSummaryDto(string TimeZone, UsageTotalsDto Today, UsageTotalsDto Last7Days, UsageTotalsDto Last30Days, IReadOnlyList<UsageRowDto> TopAgents);

/// <summary>
/// Usage aggregation (spec 18 OB-05) over <c>usage_records</c> through the workspace-filtered context, in EF LINQ only.
/// Agent, model and purpose groups are summed by the database; days are local dates in the workspace's time zone, which
/// no portable SQL can compute, so the matching rows are streamed (only the columns needed) and summed per day.
/// </summary>
public sealed class UsageReportService(OtomoDbContext db, TimeProvider time)
{
    /// <summary>Usage records are kept 400 days (retention); a report covers at most that.</summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(400);

    public const string NoAgentKey = "none";
    public const int TopAgentCount = 5;

    /// <summary>The usage report; with <c>agentId</c> only that agent's usage (its Activity tab, spec 23 §7.3).</summary>
    public async Task<UsageReportDto> ReportAsync(DateTimeOffset? from, DateTimeOffset? to, UsageGroupBy groupBy, UsageGroupBy? splitBy, Guid? agentId, CancellationToken ct)
    {
        var end = to ?? time.GetUtcNow();
        var start = from ?? end - TimeSpan.FromDays(30);
        if (start >= end)
        {
            throw OtomoException.Validation("invalid_range", "from must be before to.");
        }
        if (end - start > MaxRange)
        {
            throw OtomoException.Validation("invalid_range", "A usage report covers at most 400 days.");
        }
        if (splitBy == groupBy || splitBy == UsageGroupBy.Day)
        {
            throw OtomoException.Validation("invalid_split", "splitBy must be agent, model, purpose or source, and differ from groupBy.");
        }
        var zone = await ZoneAsync(ct);
        var rows = groupBy == UsageGroupBy.Day
            ? await ByDayAsync(start, end, splitBy, agentId, zone, ct)
            : await GroupedAsync(start, end, groupBy, splitBy, agentId, ct);
        return new UsageReportDto(start, end, groupBy, splitBy, zone.Id, await LabelAsync(rows, groupBy, splitBy, ct), agentId);
    }

    public async Task<UsageSummaryDto> SummaryAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var now = time.GetUtcNow();
        var today = LocalMidnight(now, zone);
        var week = LocalMidnight(today.AddDays(-6).AddHours(12), zone);
        var month = LocalMidnight(today.AddDays(-29).AddHours(12), zone);
        // Bucket 2 = today, 1 = the rest of the last 7 days, 0 = the rest of the last 30 days.
        var buckets = await db.UsageRecords.AsNoTracking()
            .Where(u => u.CreatedAt >= month && u.CreatedAt < now)
            .GroupBy(u => u.CreatedAt >= today ? 2 : u.CreatedAt >= week ? 1 : 0)
            .Select(g => new
            {
                Bucket = g.Key,
                Input = g.Sum(u => u.InputTokens),
                Output = g.Sum(u => u.OutputTokens),
                Cached = g.Sum(u => u.CachedInputTokens),
                Cost = g.Sum(u => u.CostMicroUsd),
                Value = g.Sum(u => u.ValueMicroUsd),
                Calls = g.Count(),
            })
            .ToListAsync(ct);
        UsageTotalsDto Since(DateTimeOffset start, int minBucket)
        {
            var parts = buckets.Where(b => b.Bucket >= minBucket).ToList();
            return new UsageTotalsDto(start, parts.Sum(p => p.Input), parts.Sum(p => p.Output), parts.Sum(p => p.Cached),
                ToUsd(parts.Sum(p => p.Cost)), parts.Sum(p => p.Calls), ToUsd(parts.Sum(p => p.Value)));
        }
        var agents = await GroupedAsync(month, now, UsageGroupBy.Agent, null, null, ct);
        var top = agents.OrderByDescending(a => a.CostUsd).ThenByDescending(a => a.InputTokens + a.OutputTokens).ThenBy(a => a.Key, StringComparer.Ordinal)
            .Take(TopAgentCount).ToList();
        return new UsageSummaryDto(zone.Id, Since(today, 2), Since(week, 1), Since(month, 0), await LabelAsync(top, UsageGroupBy.Agent, null, ct));
    }

    /// <summary>
    /// Today, the last 7 and the last 30 days per source (spec 28 §5.1), keyed like <see cref="UsageGroupBy.Source"/> rows;
    /// <see cref="UsageTotalsCache"/> keeps the result for 30 s.
    /// </summary>
    public async Task<SourceTotals> SourceTotalsAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var now = time.GetUtcNow();
        var today = LocalMidnight(now, zone);
        var week = LocalMidnight(today.AddDays(-6).AddHours(12), zone);
        var month = LocalMidnight(today.AddDays(-29).AddHours(12), zone);
        var buckets = await db.UsageRecords.AsNoTracking()
            .Where(u => u.CreatedAt >= month && u.CreatedAt < now)
            .GroupBy(u => new { Bucket = u.CreatedAt >= today ? 2 : u.CreatedAt >= week ? 1 : 0, u.ConnectionId, u.CliAccountId })
            .Select(g => new
            {
                g.Key.Bucket,
                g.Key.ConnectionId,
                g.Key.CliAccountId,
                Input = g.Sum(u => u.InputTokens),
                Output = g.Sum(u => u.OutputTokens),
                Cached = g.Sum(u => u.CachedInputTokens),
                Cost = g.Sum(u => u.CostMicroUsd),
                Value = g.Sum(u => u.ValueMicroUsd),
                Calls = g.Count(),
            })
            .ToListAsync(ct);
        var totals = new Dictionary<string, UsagePeriodsDto>(StringComparer.Ordinal);
        foreach (var source in buckets.GroupBy(b => SourceKey(b.ConnectionId, b.CliAccountId)))
        {
            UsageTotalsDto Since(DateTimeOffset start, int minBucket)
            {
                var parts = source.Where(b => b.Bucket >= minBucket).ToList();
                return new UsageTotalsDto(start, parts.Sum(p => p.Input), parts.Sum(p => p.Output), parts.Sum(p => p.Cached),
                    ToUsd(parts.Sum(p => p.Cost)), parts.Sum(p => p.Calls), ToUsd(parts.Sum(p => p.Value)));
            }
            totals[source.Key] = new UsagePeriodsDto(Since(today, 2), Since(week, 1), Since(month, 0));
        }
        return new SourceTotals(totals, new UsagePeriodsDto(Empty(today), Empty(week), Empty(month)));
        static UsageTotalsDto Empty(DateTimeOffset from) => new(from, 0, 0, 0, 0, 0);
    }

    /// <summary>The key of a usage record's source: its CLI account, else its connection, else <c>none</c>.</summary>
    public static string SourceKey(Guid connectionId, Guid? cliAccountId) =>
        cliAccountId is { } account ? CliAccountKeyPrefix + account
        : connectionId != Guid.Empty ? ConnectionKeyPrefix + connectionId
        : NoAgentKey;

    public const string ConnectionKeyPrefix = "connection:";
    public const string CliAccountKeyPrefix = "cli-account:";

    /// <summary>The workspace's zone (spec 02 <c>WorkspaceSettings.TimeZone</c>), else the server's, as for cron triggers.</summary>
    /// <summary>The workspace's time zone (spec 16), the server's when none is set.</summary>
    internal async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        // The settings are read whole: a member of the JSON column in the query would be translated to a JSON path on
        // PostgreSQL, which does not match the camelCase document.
        var settings = await db.Workspaces.AsNoTracking().Where(w => w.Id == db.CurrentWorkspaceId).Select(w => w.Settings).FirstOrDefaultAsync(ct);
        return CronSchedule.WorkspaceZone(settings?.TimeZone, time);
    }

    /// <summary>The start of the local day that contains <paramref name="instant"/>, as a UTC instant.</summary>
    internal static DateTimeOffset LocalMidnight(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone).Date;
        // A midnight that does not exist (a daylight-saving jump at midnight) starts at the first valid minute.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    internal static string DayKey(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private IQueryable<UsageRecord> Records(DateTimeOffset start, DateTimeOffset end, Guid? agentId)
    {
        var records = db.UsageRecords.AsNoTracking().Where(u => u.CreatedAt >= start && u.CreatedAt < end);
        return agentId is { } id ? records.Where(u => u.AgentId == id) : records;
    }

    private async Task<List<UsageRowDto>> ByDayAsync(DateTimeOffset start, DateTimeOffset end, UsageGroupBy? splitBy, Guid? agentId, TimeZoneInfo zone, CancellationToken ct)
    {
        var sums = new Dictionary<(string Day, string? Series), Sums>();
        var records = Records(start, end, agentId)
            .Select(u => new { u.CreatedAt, u.AgentId, u.ModelId, u.Purpose, u.ConnectionId, u.CliAccountId, u.InputTokens, u.OutputTokens, u.CachedInputTokens, u.CostMicroUsd, u.ValueMicroUsd })
            .AsAsyncEnumerable();
        await foreach (var u in records.WithCancellation(ct))
        {
            var series = splitBy switch
            {
                UsageGroupBy.Agent => AgentKey(u.AgentId),
                UsageGroupBy.Model => u.ModelId,
                UsageGroupBy.Purpose => u.Purpose.ToString(),
                UsageGroupBy.Source => SourceKey(u.ConnectionId, u.CliAccountId),
                _ => null,
            };
            var key = (DayKey(u.CreatedAt, zone), series);
            sums[key] = (sums.TryGetValue(key, out var s) ? s : new Sums(key.Item1, series, 0, 0, 0, 0, 0, 0))
                .Add(u.InputTokens, u.OutputTokens, u.CachedInputTokens, u.CostMicroUsd, u.ValueMicroUsd, 1);
        }
        // Without a split every day of the range has a row, so charts need not fill gaps.
        if (splitBy is null)
        {
            for (var day = LocalMidnight(start, zone); day < end; day = LocalMidnight(day.AddHours(36), zone))
            {
                var key = (DayKey(day, zone), (string?)null);
                sums.TryAdd(key, new Sums(key.Item1, null, 0, 0, 0, 0, 0, 0));
            }
        }
        return [.. sums.Values.OrderBy(s => s.Key, StringComparer.Ordinal).ThenBy(s => s.Series, StringComparer.Ordinal).Select(s => s.ToRow())];
    }

    private async Task<List<UsageRowDto>> GroupedAsync(DateTimeOffset start, DateTimeOffset end, UsageGroupBy groupBy, UsageGroupBy? splitBy, Guid? agentId, CancellationToken ct)
    {
        var records = Records(start, end, agentId);
        // The database sums per (key, split key); keys are typed columns, turned into strings afterwards.
        var grouped = await records
            .GroupBy(u => new
            {
                Agent = groupBy == UsageGroupBy.Agent || splitBy == UsageGroupBy.Agent ? u.AgentId : null,
                Model = groupBy == UsageGroupBy.Model || splitBy == UsageGroupBy.Model ? u.ModelId : null,
                Purpose = groupBy == UsageGroupBy.Purpose || splitBy == UsageGroupBy.Purpose ? (ModelPurpose?)u.Purpose : null,
                Connection = groupBy == UsageGroupBy.Source || splitBy == UsageGroupBy.Source ? (Guid?)u.ConnectionId : null,
                Account = groupBy == UsageGroupBy.Source || splitBy == UsageGroupBy.Source ? u.CliAccountId : null,
            })
            .Select(g => new
            {
                g.Key.Agent,
                g.Key.Model,
                g.Key.Purpose,
                g.Key.Connection,
                g.Key.Account,
                Input = g.Sum(u => u.InputTokens),
                Output = g.Sum(u => u.OutputTokens),
                Cached = g.Sum(u => u.CachedInputTokens),
                Cost = g.Sum(u => u.CostMicroUsd),
                Value = g.Sum(u => u.ValueMicroUsd),
                Calls = g.Count(),
            })
            .ToListAsync(ct);
        string? KeyOf(UsageGroupBy? by, Guid? agent, string? model, ModelPurpose? purpose, Guid? connection, Guid? account) => by switch
        {
            UsageGroupBy.Agent => AgentKey(agent),
            UsageGroupBy.Model => model,
            UsageGroupBy.Purpose => purpose?.ToString(),
            UsageGroupBy.Source => SourceKey(connection ?? Guid.Empty, account),
            _ => null,
        };
        // Sources merge after the database: the key ignores the connection of usage that has an account.
        return [.. grouped
            .Select(g => new Sums(KeyOf(groupBy, g.Agent, g.Model, g.Purpose, g.Connection, g.Account)!, KeyOf(splitBy, g.Agent, g.Model, g.Purpose, g.Connection, g.Account),
                g.Input, g.Output, g.Cached, g.Cost, g.Value, g.Calls))
            .GroupBy(s => (s.Key, s.Series))
            .Select(g => g.Aggregate((a, b) => a.Add(b.Input, b.Output, b.Cached, b.CostMicroUsd, b.ValueMicroUsd, b.Calls)))
            .OrderByDescending(s => s.CostMicroUsd).ThenByDescending(s => s.Input + s.Output).ThenBy(s => s.Key, StringComparer.Ordinal).ThenBy(s => s.Series, StringComparer.Ordinal)
            .Select(s => s.ToRow())];
    }

    /// <summary>Adds agent names and model display names to keys and series.</summary>
    private async Task<IReadOnlyList<UsageRowDto>> LabelAsync(IReadOnlyList<UsageRowDto> rows, UsageGroupBy groupBy, UsageGroupBy? splitBy, CancellationToken ct)
    {
        var agentIds = rows.SelectMany(r => new[] { groupBy == UsageGroupBy.Agent ? r.Key : null, splitBy == UsageGroupBy.Agent ? r.Series : null })
            .Select(k => Guid.TryParse(k, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct().ToList();
        var modelIds = rows.SelectMany(r => new[] { groupBy == UsageGroupBy.Model ? r.Key : null, splitBy == UsageGroupBy.Model ? r.Series : null })
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var agents = agentIds.Count == 0 ? [] : await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id.ToString(), a => a.Name, ct);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        if (groupBy == UsageGroupBy.Source || splitBy == UsageGroupBy.Source)
        {
            foreach (var c in await db.ProviderConnections.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(ct))
            {
                sources[ConnectionKeyPrefix + c.Id] = c.Name;
            }
            foreach (var a in await db.CliAccounts.AsNoTracking().Select(a => new { a.Id, a.Name }).ToListAsync(ct))
            {
                sources[CliAccountKeyPrefix + a.Id] = a.Name;
            }
        }
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        if (modelIds.Count > 0)
        {
            var connections = db.ProviderConnections.Select(c => c.Id);
            foreach (var m in await db.ModelInfos.AsNoTracking().Where(m => modelIds.Contains(m.ModelId) && connections.Contains(m.ConnectionId))
                .Select(m => new { m.ModelId, m.DisplayName }).ToListAsync(ct))
            {
                models.TryAdd(m.ModelId, m.DisplayName);
            }
        }
        string? Label(UsageGroupBy? by, string? key) => key is null ? null : by switch
        {
            UsageGroupBy.Agent => agents.GetValueOrDefault(key),
            UsageGroupBy.Model => models.GetValueOrDefault(key),
            UsageGroupBy.Source => sources.GetValueOrDefault(key),
            _ => null,
        };
        return [.. rows.Select(r => r with { Label = Label(groupBy, r.Key), SeriesLabel = Label(splitBy, r.Series) })];
    }

    private static string AgentKey(Guid? agentId) => agentId?.ToString() ?? NoAgentKey;

    internal static decimal ToUsd(long microUsd) => microUsd / 1_000_000m;

    private sealed record Sums(string Key, string? Series, long Input, long Output, long Cached, long CostMicroUsd, long ValueMicroUsd, int Calls)
    {
        public Sums Add(long input, long output, long cached, long cost, long value, int calls) => this with
        {
            Input = Input + input,
            Output = Output + output,
            Cached = Cached + cached,
            CostMicroUsd = CostMicroUsd + cost,
            ValueMicroUsd = ValueMicroUsd + value,
            Calls = Calls + calls,
        };

        public UsageRowDto ToRow() => new(Key, null, Series, null, Input, Output, Cached, ToUsd(CostMicroUsd), Calls, ToUsd(ValueMicroUsd));
    }
}

/// <summary>Usage per source; <see cref="Of"/> gives zeros for a source without usage.</summary>
public sealed record SourceTotals(IReadOnlyDictionary<string, UsagePeriodsDto> BySource, UsagePeriodsDto None)
{
    public UsagePeriodsDto Of(string key) => BySource.TryGetValue(key, out var totals) ? totals : None;

    public UsagePeriodsDto OfConnection(Guid id) => Of(UsageReportService.ConnectionKeyPrefix + id);

    public UsagePeriodsDto OfAccount(Guid id) => Of(UsageReportService.CliAccountKeyPrefix + id);
}

/// <summary>Keeps <see cref="UsageReportService.SourceTotalsAsync"/> for 30 s (spec 28 §6.9): cards poll, totals move slowly.</summary>
public sealed class UsageTotalsCache(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, SourceTotals Totals)? _last;

    public void Dispose() => _gate.Dispose();

    public async Task<SourceTotals> GetAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        await _gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (_last is { } last && now - last.At < Lifetime && now >= last.At)
            {
                return last.Totals;
            }
            var totals = await new UsageReportService(db, time).SourceTotalsAsync(ct);
            _last = (now, totals);
            return totals;
        }
        finally
        {
            _gate.Release();
        }
    }
}
