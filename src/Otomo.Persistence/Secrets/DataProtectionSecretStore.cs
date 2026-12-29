using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence.References;
using Secret = Otomo.Core.Entities.Secret;

namespace Otomo.Persistence.Secrets;

/// <summary>
/// Secrets encrypted with ASP.NET Data Protection, purpose <c>Otomo.Secrets.v1</c> (spec 02 §5.4).
/// The key ring lives in <c>DataDir/keys</c>: losing it makes every secret unreadable.
/// </summary>
public sealed class DataProtectionSecretStore(
    OtomoDbContext db,
    IDataProtectionProvider dataProtection,
    ReferenceGuard references,
    TimeProvider time,
    ILogger<DataProtectionSecretStore> logger,
    IEnumerable<ISecretChangeListener>? listeners = null) : ISecretStore
{
    public const string Purpose = "Otomo.Secrets.v1";
    private static readonly TimeSpan LastUsedDebounce = TimeSpan.FromMinutes(1);
    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    public async Task<Secret> CreateAsync(string name, string value, SecretKind kind, string? description, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        if (await db.Secrets.AnyAsync(s => s.Name == name, ct))
        {
            throw OtomoException.Conflict("already_exists", $"A secret named {name} already exists.");
        }
        var secret = new Secret { Name = name, Description = description, Kind = kind };
        SetValue(secret, value);
        db.Secrets.Add(secret);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Created secret {SecretName}", name);
        return secret;
    }

    public async Task UpdateValueAsync(Guid secretId, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        var secret = await FindAsync(secretId, ct);
        SetValue(secret, value);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Updated value of secret {SecretName}", secret.Name);
        Notify(secretId);
    }

    public async Task<string> RevealAsync(Guid secretId, string purpose, CancellationToken ct)
    {
        var secret = await FindAsync(secretId, ct, tracking: false);
        var value = Encoding.UTF8.GetString(_protector.Unprotect(secret.CipherText));
        var now = time.GetUtcNow();
        if (secret.LastUsedAt is null || now - secret.LastUsedAt >= LastUsedDebounce)
        {
            // A plain update: reveals run in parallel and must not trip the secret's concurrency stamp (its ETag).
            await db.Secrets.Where(s => s.Id == secretId).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastUsedAt, now), ct);
            secret.LastUsedAt = now;
            if (db.Secrets.Local.FirstOrDefault(s => s.Id == secretId) is { } tracked)
            {
                var lastUsed = db.Entry(tracked).Property(s => s.LastUsedAt);
                lastUsed.OriginalValue = now;
                lastUsed.CurrentValue = now;
            }
        }
        logger.LogInformation("Revealed secret {SecretName} for {Purpose}", secret.Name, purpose);
        return value;
    }

    public async Task DeleteAsync(Guid secretId, CancellationToken ct)
    {
        var secret = await FindAsync(secretId, ct);
        var usages = await FindUsagesAsync(secretId, ct);
        if (usages.Count > 0)
        {
            var error = OtomoException.Conflict("secret_in_use", $"Secret {secret.Name} is used by: {string.Join(", ", usages)}.");
            error.Details["usedBy"] = usages;
            throw error;
        }
        db.Secrets.Remove(secret);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Deleted secret {SecretName}", secret.Name);
        Notify(secretId);
    }

    private void Notify(Guid secretId)
    {
        foreach (var listener in listeners ?? [])
        {
            try
            {
                listener.SecretChanged(secretId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "A listener failed after secret {SecretId} changed", secretId);
            }
        }
    }

    /// <summary>Everything that references the secret: connections, MCP servers, templates and agents.</summary>
    public async Task<IReadOnlyList<string>> FindUsagesAsync(Guid secretId, CancellationToken ct)
    {
        var usages = new List<string>();
        usages.AddRange((await db.ProviderConnections.AsNoTracking().Where(c => c.ApiKeySecretId == secretId)
            .Select(c => c.Name).ToListAsync(ct)).Select(n => $"provider connection {n}"));
        usages.AddRange((await db.CliAccounts.AsNoTracking().Where(c => c.ApiKeySecretId == secretId)
            .Select(c => c.Name).ToListAsync(ct)).Select(n => $"CLI account {n}"));

        var mcpServers = await db.McpServers.AsNoTracking().ToListAsync(ct);
        usages.AddRange(mcpServers
            .Where(m => m.OAuthTokenSecretId == secretId || m.SecretEnv.ContainsValue(secretId) || m.SecretHeaders.ContainsValue(secretId))
            .Select(m => $"MCP server {m.Name}"));

        var templates = await db.SandboxTemplates.AsNoTracking().ToListAsync(ct);
        usages.AddRange(templates
            .Where(t => t.SecretEnvVars.ContainsValue(secretId) || t.Repos.Any(r => r.SecretId == secretId))
            .Select(t => $"sandbox template {t.Name}"));

        usages.AddRange((await references.FindAgentsReferencingAsync(ReferencedKind.Secret, secretId, ct)).Select(n => $"agent {n}"));
        return usages;
    }

    private async Task<Secret> FindAsync(Guid secretId, CancellationToken ct, bool tracking = true) =>
        await (tracking ? db.Secrets : db.Secrets.AsNoTracking()).FirstOrDefaultAsync(s => s.Id == secretId, ct)
        ?? throw OtomoException.NotFound("secret_not_found", $"Secret {secretId} does not exist.");

    private void SetValue(Secret secret, string value)
    {
        secret.CipherText = _protector.Protect(Encoding.UTF8.GetBytes(value));
        // Short values would be mostly revealed by their last 4 characters.
        secret.Hint = value.Length >= 12 ? value[^4..] : "";
    }
}
