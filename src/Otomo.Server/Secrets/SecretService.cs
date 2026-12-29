using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Notifications;

namespace Otomo.Server.Secrets;

/// <summary>
/// Where a secret is used: <c>kind</c> is providerConnection, mcpServer, sandboxTemplate, notificationChannel or agent.
/// For an agent, <c>section</c> is the agent settings section that has the reference: <c>harness</c> (the external CLI's
/// API key) or <c>sandbox</c> (a secret variable, spec 32 §7).
/// </summary>
public sealed record SecretUsageDto(string Kind, Guid Id, string Name, string? Section = null);

/// <summary>A secret's metadata (spec 20 §5). There is no field for the value: values are write-only.</summary>
public sealed record SecretDto(
    Guid Id, string Name, SecretKind Kind, string Hint, string? Description, DateTimeOffset? LastUsedAt,
    IReadOnlyList<SecretUsageDto> UsedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record SecretCreateRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    [property: Required, StringLength(SecretService.MaxValueLength, MinimumLength = 1)] string Value,
    SecretKind Kind = SecretKind.Generic,
    [property: StringLength(500)] string? Description = null);

/// <summary>A new value (rotation) and/or a new description; a null field stays as it is.</summary>
public sealed record SecretUpdateRequest(
    [property: StringLength(SecretService.MaxValueLength, MinimumLength = 1)] string? Value = null,
    [property: StringLength(500)] string? Description = null);

/// <summary>
/// The Secrets settings page (spec 20 §5, ST-07): metadata and where each secret is used, create, rotate, describe and
/// delete. Values go in through <see cref="ISecretStore"/> and never come out: no DTO here has a field for one.
/// <c>usedBy</c> scans provider connections, MCP servers, sandbox templates, every user's notification channels and the
/// agents whose external CLI uses the secret as its API key.
/// </summary>
public sealed class SecretService(OtomoDbContext db, ISecretStore store)
{
    public const int MaxValueLength = 16 * 1024;

    public async Task<IReadOnlyList<SecretDto>> ListAsync(CancellationToken ct)
    {
        var secrets = await db.Secrets.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var usages = await FindUsagesAsync(ct);
        return [.. secrets.Select(s => ToDto(s, usages))];
    }

    public async Task<Secret> FindAsync(Guid id, bool tracking, CancellationToken ct) =>
        await (tracking ? db.Secrets : db.Secrets.AsNoTracking()).FirstOrDefaultAsync(s => s.Id == id, ct)
        ?? throw OtomoException.NotFound("secret_not_found", "The secret does not exist.");

    public async Task<SecretDto> ToDtoAsync(Secret secret, CancellationToken ct) => ToDto(secret, await FindUsagesAsync(ct));

    public async Task<Secret> CreateAsync(SecretCreateRequest request, Guid? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = request.Name.Trim();
        if (await db.Secrets.AnyAsync(s => s.Name == name, ct))
        {
            throw OtomoException.Conflict("name_taken", $"There is already a secret named {name}.");
        }
        var secret = await store.CreateAsync(name, request.Value, request.Kind, Normalize(request.Description), ct);
        if (userId is not null)
        {
            secret.CreatedByUserId = userId;
            await db.SaveChangesAsync(ct);
        }
        return secret;
    }

    /// <summary>Changes the description and, with a value, rotates it; one save, so the stamp moves once.</summary>
    public async Task UpdateAsync(Secret secret, SecretUpdateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Description is not null)
        {
            secret.Description = Normalize(request.Description);
        }
        if (request.Value is not null)
        {
            // The store finds the same tracked entity in this scope, sets the cipher text and saves both changes.
            await store.UpdateValueAsync(secret.Id, request.Value, ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Refuses with 409 <c>secret_in_use</c> and <c>usedBy</c> while anything references the secret.</summary>
    public async Task DeleteAsync(Secret secret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var usedBy = (await FindUsagesAsync(ct)).GetValueOrDefault(secret.Id) ?? [];
        if (usedBy.Count > 0)
        {
            var error = OtomoException.Conflict(
                "secret_in_use", $"{secret.Name} is used by: {string.Join(", ", usedBy.Select(u => u.Name))}. Remove it there first.");
            error.Details["usedBy"] = usedBy;
            throw error;
        }
        await store.DeleteAsync(secret.Id, ct);
    }

    /// <summary>Every reference to every secret of the workspace, by secret ID.</summary>
    public async Task<Dictionary<Guid, List<SecretUsageDto>>> FindUsagesAsync(CancellationToken ct)
    {
        var usages = new Dictionary<Guid, List<SecretUsageDto>>();
        void Add(Guid? secretId, string kind, Guid id, string name, string? section = null)
        {
            if (secretId is not { } s)
            {
                return;
            }
            var list = usages.TryGetValue(s, out var found) ? found : usages[s] = [];
            if (!list.Any(u => u.Kind == kind && u.Id == id && u.Section == section))
            {
                list.Add(new SecretUsageDto(kind, id, name, section));
            }
        }

        foreach (var c in await db.ProviderConnections.AsNoTracking().Where(c => c.ApiKeySecretId != null)
            .Select(c => new { c.Id, c.Name, c.ApiKeySecretId }).ToListAsync(ct))
        {
            Add(c.ApiKeySecretId, "providerConnection", c.Id, c.Name);
        }
        foreach (var c in await db.CliAccounts.AsNoTracking().Where(c => c.ApiKeySecretId != null)
            .Select(c => new { c.Id, c.Name, c.ApiKeySecretId }).ToListAsync(ct))
        {
            Add(c.ApiKeySecretId, "cliAccount", c.Id, c.Name);
        }
        foreach (var m in await db.McpServers.AsNoTracking().ToListAsync(ct))
        {
            foreach (var id in m.SecretEnv.Values.Concat(m.SecretHeaders.Values).Append(m.OAuthTokenSecretId ?? Guid.Empty))
            {
                Add(id == Guid.Empty ? null : id, "mcpServer", m.Id, m.Name);
            }
        }
        foreach (var t in await db.SandboxTemplates.AsNoTracking().ToListAsync(ct))
        {
            foreach (var id in t.SecretEnvVars.Values.Concat(t.Repos.Where(r => r.SecretId is not null).Select(r => r.SecretId!.Value)))
            {
                Add(id, "sandboxTemplate", t.Id, t.Name);
            }
        }
        foreach (var value in await db.UserPreferences.AsNoTracking().Where(p => p.Key == NotificationSettingsStore.Key)
            .Select(p => p.Value).ToListAsync(ct))
        {
            var settings = value.Deserialize<StoredNotificationSettings>(OtomoJson.Options);
            foreach (var channel in settings?.Channels ?? [])
            {
                Add(channel.UrlSecretId, "notificationChannel", channel.Id, channel.Name);
                Add(channel.TokenSecretId, "notificationChannel", channel.Id, channel.Name);
            }
        }
        var agents = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            select new { agent.Id, agent.Name, version.Config }).ToListAsync(ct);
        foreach (var a in agents)
        {
            Add(a.Config.Harness.ExternalCli?.ApiKeySecretId, "agent", a.Id, a.Name, "harness");
            foreach (var id in Otomo.Core.Agents.AgentConfigNormalizer.Normalize(a.Config).Sandbox.SecretEnv.Values)
            {
                Add(id, "agent", a.Id, a.Name, "sandbox"); // spec 32 §6.6
            }
        }
        return usages;
    }

    private static SecretDto ToDto(Secret s, Dictionary<Guid, List<SecretUsageDto>> usages) =>
        new(s.Id, s.Name, s.Kind, s.Hint, s.Description, s.LastUsedAt, usages.GetValueOrDefault(s.Id) ?? [], s.CreatedAt, s.UpdatedAt);

    private static string? Normalize(string? description) => string.IsNullOrWhiteSpace(description) ? null : description.Trim();
}
