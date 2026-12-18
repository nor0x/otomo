using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Mcp;
using Otomo.Persistence;
using Otomo.Persistence.References;

namespace Otomo.Server.Mcp;

/// <summary>A secret of a server: an existing secret (<c>SecretId</c>) or a new value stored as a secret (<c>Value</c>). Write-only.</summary>
public sealed record McpSecretInput(Guid? SecretId = null, [property: StringLength(20_000)] string? Value = null);

/// <summary>
/// Create or replace an MCP server definition (spec 13 §5.3). Secret maps are complete: a key that is left out is
/// removed; <c>{}</c> for a key keeps its current secret. <c>BearerToken</c> is the token for <c>Auth = Bearer</c>.
/// </summary>
public sealed record McpServerRequest(
    [property: Required, StringLength(48)] string Name,
    McpTransport Transport,
    [property: StringLength(1000)] string? Command = null,
    string[]? Args = null,
    Dictionary<string, string>? Env = null,
    Dictionary<string, McpSecretInput>? SecretEnv = null,
    [property: StringLength(2000)] string? Url = null,
    Dictionary<string, string>? Headers = null,
    Dictionary<string, McpSecretInput>? SecretHeaders = null,
    McpAuth Auth = McpAuth.None,
    McpSecretInput? BearerToken = null,
    ToolApprovalOverride DefaultApproval = ToolApprovalOverride.Inherit,
    bool Enabled = true);

public sealed record McpSecretDto(string Name, Guid SecretId, string? SecretName, string? Hint);

public sealed record McpToolDto(string Name, string ToolName, string? Description, JsonElement InputSchema, JsonElement? Annotations, string Risk, string Replay);

/// <summary>A server without secret values; <c>Status</c> is <c>unknown</c>, <c>connected</c>, <c>error</c> or <c>needs_reauth</c>.</summary>
public sealed record McpServerDto(
    Guid Id,
    string Name,
    McpTransport Transport,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyList<McpSecretDto> SecretEnv,
    string? Url,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<McpSecretDto> SecretHeaders,
    McpAuth Auth,
    bool HasBearerToken,
    bool OAuthConnected,
    ToolApprovalOverride DefaultApproval,
    bool Enabled,
    int ToolCount,
    DateTimeOffset? ToolCacheUpdatedAt,
    string Status,
    string? LastError,
    IReadOnlyList<string> UsedBy);

public sealed record McpImportRequest([property: Required, StringLength(200_000)] string Json);

public sealed record McpImportResult(IReadOnlyList<McpServerDto> Created, IReadOnlyList<string> Warnings);

/// <summary>MCP server definitions (spec 13 §5.3, MC-01). Secret values are stored as secrets this server owns and never returned.</summary>
public sealed partial class McpServerService(OtomoDbContext db, ISecretStore secrets, ReferenceGuard references, McpServerStatus status)
{
    /// <summary>The header that carries the token of <c>Auth = Bearer</c>; its secret holds the bare token.</summary>
    public const string BearerHeader = "Authorization";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex EnvNamePattern();

    [GeneratedRegex("^[!#$%&'*+.^_`|~0-9A-Za-z-]{1,128}$")]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex("(TOKEN|KEY|SECRET|PASSWORD|PASSWD|CREDENTIAL|AUTH|PAT)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretNameHint();

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Accept", "Connection", "Transfer-Encoding", "Mcp-Session-Id", "Mcp-Protocol-Version",
    };

    public async Task<IReadOnlyList<McpServerDto>> ListAsync(CancellationToken ct)
    {
        var servers = await db.McpServers.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var result = new List<McpServerDto>(servers.Count);
        foreach (var server in servers)
        {
            result.Add(await ToDtoAsync(server, ct));
        }
        return result;
    }

    public async Task<McpServer> FindAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.McpServers : db.McpServers.AsNoTracking();
        return await query.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw OtomoException.NotFound("mcp_server_not_found", "The MCP server does not exist.");
    }

    public async Task<McpServer> CreateAsync(McpServerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var server = new McpServer { Id = Guid.CreateVersion7() };
        await ApplyAsync(server, request, ct);
        db.McpServers.Add(server);
        await db.SaveChangesAsync(ct);
        return server;
    }

    public async Task<McpServer> UpdateAsync(McpServer server, McpServerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(request);
        var before = OwnedSecretIds(server);
        var reachedBefore = Reach(server);
        await ApplyAsync(server, request, ct);
        if (Reach(server) != reachedBefore)
        {
            // Another endpoint or command: the cached tools and status no longer describe it.
            server.ToolCache = [];
            server.ToolCacheUpdatedAt = null;
            status.Forget(server.Id);
        }
        await db.SaveChangesAsync(ct);
        await DeleteUnusedOwnedSecretsAsync(server, before, ct);
        return server;
    }

    /// <summary>Deletes a server no current agent version binds (<c>409 in_use</c> otherwise), with the secrets it owns.</summary>
    public async Task DeleteAsync(McpServer server, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        await references.EnsureUnreferencedAsync(ReferencedKind.McpServer, server.Id, ct);
        var owned = OwnedSecretIds(server);
        db.McpServers.Remove(server);
        await db.SaveChangesAsync(ct);
        await DeleteUnusedOwnedSecretsAsync(server, owned, ct);
        status.Forget(server.Id);
    }

    public async Task<McpServerDto> ToDtoAsync(McpServer server, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        var ids = server.SecretEnv.Values.Concat(server.SecretHeaders.Values).ToArray();
        var known = await db.Secrets.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.Name, s.Hint }).ToDictionaryAsync(s => s.Id, ct);
        List<McpSecretDto> Secrets(IEnumerable<KeyValuePair<string, Guid>> map) =>
            [.. map.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new McpSecretDto(e.Key, e.Value, known.GetValueOrDefault(e.Value)?.Name, known.GetValueOrDefault(e.Value)?.Hint))];
        var (state, error) = status.Get(server.Id);
        if (server.Auth == McpAuth.OAuth && server.OAuthTokenSecretId is null)
        {
            state = "needs_reauth";
        }
        var usedBy = await references.FindAgentsReferencingAsync(ReferencedKind.McpServer, server.Id, ct);
        return new McpServerDto(
            server.Id, server.Name, server.Transport, server.Command, server.Args, server.Env,
            Secrets(server.SecretEnv),
            server.Url, server.Headers,
            Secrets(server.SecretHeaders.Where(h => !(server.Auth == McpAuth.Bearer && h.Key == BearerHeader))),
            server.Auth,
            server.Auth == McpAuth.Bearer && server.SecretHeaders.ContainsKey(BearerHeader),
            server.OAuthTokenSecretId is not null && state != "needs_reauth",
            server.DefaultApproval, server.Enabled, server.ToolCache.Length, server.ToolCacheUpdatedAt, state, error, usedBy);
    }

    // Import (spec 13 §5.3): the "mcpServers" JSON of desktop AI apps.

    public async Task<McpImportResult> ImportAsync(string json, CancellationToken ct)
    {
        JsonElement root;
        try
        {
            root = JsonElement.Parse(json);
        }
        catch (JsonException ex)
        {
            throw OtomoException.Validation("invalid_json", $"The JSON is not valid: {ex.Message}");
        }
        var map = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("mcpServers", out var a) ? a
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("servers", out var b) ? b
            : root;
        if (map.ValueKind != JsonValueKind.Object)
        {
            throw OtomoException.Validation("invalid_json", "Expected an object like { \"mcpServers\": { \"name\": { \"command\": … } } }.");
        }
        var created = new List<McpServerDto>();
        var warnings = new List<string>();
        foreach (var entry in map.EnumerateObject())
        {
            try
            {
                var request = await FromImportAsync(entry.Name, entry.Value, warnings, ct);
                if (request is null)
                {
                    continue;
                }
                var server = await CreateAsync(request, ct);
                created.Add(await ToDtoAsync(server, ct));
            }
            catch (OtomoException ex) when (ex.StatusCode is 400 or 409 or 422)
            {
                db.ChangeTracker.Clear();
                warnings.Add($"{entry.Name}: {ex.Message}");
            }
        }
        return new McpImportResult(created, warnings);
    }

    private async Task<McpServerRequest?> FromImportAsync(string originalName, JsonElement spec, List<string> warnings, CancellationToken ct)
    {
        if (spec.ValueKind != JsonValueKind.Object)
        {
            warnings.Add($"{originalName}: not an object; skipped.");
            return null;
        }
        var name = await UniqueNameAsync(SanitizeName(originalName), ct);
        if (name != originalName)
        {
            warnings.Add($"{originalName}: imported as '{name}'.");
        }
        static Dictionary<string, string> Strings(JsonElement e, string property) =>
            e.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.Object
                ? p.EnumerateObject().Where(x => x.Value.ValueKind == JsonValueKind.String).ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal)
                : [];
        var placeholders = new List<string>();
        (Dictionary<string, string> Plain, Dictionary<string, McpSecretInput> Secret) Split(Dictionary<string, string> values, Func<string, bool> isSecret)
        {
            var plain = new Dictionary<string, string>(StringComparer.Ordinal);
            var secret = new Dictionary<string, McpSecretInput>(StringComparer.Ordinal);
            foreach (var (key, value) in values)
            {
                if (value.Contains("${", StringComparison.Ordinal))
                {
                    placeholders.Add(key);
                }
                else if (isSecret(key))
                {
                    secret[key] = new McpSecretInput(Value: value);
                }
                else
                {
                    plain[key] = value;
                }
            }
            return (plain, secret);
        }

        McpServerRequest request;
        if (spec.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String)
        {
            var args = spec.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                : [];
            var (env, secretEnv) = Split(Strings(spec, "env"), k => SecretNameHint().IsMatch(k));
            request = new McpServerRequest(name, McpTransport.Stdio, command.GetString(), args, env, secretEnv);
        }
        else if ((spec.TryGetProperty("url", out var url) || spec.TryGetProperty("serverUrl", out url)) && url.ValueKind == JsonValueKind.String)
        {
            var (headers, secretHeaders) = Split(Strings(spec, "headers"), k => k.Equals(BearerHeader, StringComparison.OrdinalIgnoreCase) || SecretNameHint().IsMatch(k));
            var auth = McpAuth.None;
            McpSecretInput? bearer = null;
            var authorization = secretHeaders.Keys.FirstOrDefault(k => k.Equals(BearerHeader, StringComparison.OrdinalIgnoreCase));
            if (authorization is not null && secretHeaders[authorization].Value is { } value && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                secretHeaders.Remove(authorization);
                auth = McpAuth.Bearer;
                bearer = new McpSecretInput(Value: value["Bearer ".Length..].Trim());
            }
            request = new McpServerRequest(name, McpTransport.Http, Url: url.GetString(), Headers: headers, SecretHeaders: secretHeaders, Auth: auth, BearerToken: bearer);
        }
        else
        {
            warnings.Add($"{originalName}: needs a \"command\" or a \"url\"; skipped.");
            return null;
        }
        if (placeholders.Count > 0)
        {
            warnings.Add($"{name}: {string.Join(", ", placeholders)} use input placeholders; set their values in the server's settings.");
        }
        return request;
    }

    private static string SanitizeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '-');
        }
        var result = sb.ToString().Trim('-', '_');
        if (result.Length == 0)
        {
            result = "server";
        }
        return result.Length > 40 ? result[..40] : result;
    }

    private async Task<string> UniqueNameAsync(string name, CancellationToken ct)
    {
        var candidate = name;
        for (var i = 2; await db.McpServers.AnyAsync(s => s.Name == candidate, ct); i++)
        {
            candidate = $"{name}-{i}";
        }
        return candidate;
    }

    // Apply

    private async Task ApplyAsync(McpServer server, McpServerRequest request, CancellationToken ct)
    {
        var name = request.Name.Trim();
        if (!NamePattern().IsMatch(name))
        {
            throw Invalid("invalid_name", "The name must be 1–48 letters, digits, '_' or '-', starting with a letter or digit (it becomes part of tool names).", "name");
        }
        if (await db.McpServers.AnyAsync(s => s.Name == name && s.Id != server.Id, ct))
        {
            throw OtomoException.Conflict("already_exists", $"An MCP server named '{name}' already exists.");
        }
        server.Name = name;
        server.Transport = request.Transport;
        server.DefaultApproval = request.DefaultApproval;
        server.Enabled = request.Enabled;

        if (request.Transport == McpTransport.Stdio)
        {
            if (string.IsNullOrWhiteSpace(request.Command))
            {
                throw Invalid("command_required", "A stdio server needs a command (it runs in the agent's sandbox).", "command");
            }
            if (request.Auth != McpAuth.None)
            {
                throw Invalid("invalid_auth", "Stdio servers take credentials through secret environment variables.", "auth");
            }
            CheckNames(request.Env?.Keys, EnvNamePattern(), "env");
            CheckNames(request.SecretEnv?.Keys, EnvNamePattern(), "secretEnv");
            server.Command = request.Command.Trim();
            server.Args = request.Args ?? [];
            server.Env = new(request.Env ?? [], StringComparer.Ordinal);
            server.SecretEnv = await ResolveAllAsync(server, "ENV", server.SecretEnv, request.SecretEnv ?? [], ct);
            server.Url = null;
            server.Headers = [];
            server.SecretHeaders = [];
            server.Auth = McpAuth.None;
        }
        else
        {
            if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            {
                throw Invalid("invalid_url", "An HTTP server needs an absolute http(s) URL.", "url");
            }
            if (!string.IsNullOrEmpty(url.UserInfo))
            {
                throw Invalid("invalid_url", "Put credentials in a secret header, not in the URL.", "url");
            }
            CheckNames(request.Headers?.Keys, HeaderNamePattern(), "headers");
            CheckNames(request.SecretHeaders?.Keys, HeaderNamePattern(), "secretHeaders");
            foreach (var header in (request.Headers?.Keys.AsEnumerable() ?? []).Concat(request.SecretHeaders?.Keys.AsEnumerable() ?? []))
            {
                if (ReservedHeaders.Contains(header) || (request.Auth != McpAuth.None && header.Equals(BearerHeader, StringComparison.OrdinalIgnoreCase)))
                {
                    throw Invalid("invalid_header", $"The header '{header}' is set by otomo.", "headers");
                }
            }
            var secretHeaders = new Dictionary<string, McpSecretInput>(request.SecretHeaders ?? [], StringComparer.OrdinalIgnoreCase);
            if (request.Auth == McpAuth.Bearer)
            {
                secretHeaders[BearerHeader] = request.BearerToken ?? new McpSecretInput();
            }
            server.Command = null;
            server.Args = [];
            server.Env = [];
            server.SecretEnv = [];
            server.Url = url.ToString();
            server.Headers = new(request.Headers ?? [], StringComparer.OrdinalIgnoreCase);
            server.SecretHeaders = await ResolveAllAsync(server, "HEADER", server.SecretHeaders, secretHeaders, ct);
            server.Auth = request.Auth;
        }
        if (server.Auth != McpAuth.OAuth && server.OAuthTokenSecretId is { } oauth)
        {
            // Switching away from OAuth forgets the tokens.
            server.OAuthTokenSecretId = null;
            await DeleteOwnedAsync(server, oauth, ct);
        }
    }

    private static void CheckNames(IEnumerable<string>? names, Regex pattern, string field)
    {
        foreach (var name in names ?? [])
        {
            if (!pattern.IsMatch(name))
            {
                throw Invalid("invalid_name", $"'{name}' is not a valid name.", field);
            }
        }
    }

    private async Task<Dictionary<string, Guid>> ResolveAllAsync(
        McpServer server, string kind, Dictionary<string, Guid> current, Dictionary<string, McpSecretInput> inputs, CancellationToken ct)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (key, input) in inputs)
        {
            Guid? existing = input.SecretId ?? (current.TryGetValue(key, out var kept) ? kept : null);
            result[key] = await ResolveSecretAsync(server, $"{kind}_{key}", existing, input.Value, input.SecretId is not null, ct);
        }
        return result;
    }

    /// <summary>A new value updates this server's own secret (or creates one); otherwise the referenced secret must exist.</summary>
    private async Task<Guid> ResolveSecretAsync(McpServer server, string key, Guid? secretId, string? value, bool explicitlyPicked, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(value))
        {
            if (secretId is { } id && !explicitlyPicked && await IsOwnedAsync(server, id, ct))
            {
                await secrets.UpdateValueAsync(id, value, ct);
                return id;
            }
            var created = await secrets.CreateAsync(await SecretNameAsync(server.Name, key, ct), value, SecretKind.Generic, OwnerDescription(server, key), ct);
            return created.Id;
        }
        if (secretId is not { } existing)
        {
            throw Invalid("secret_required", $"{key} needs a secret: pick one or enter a value.", "secrets");
        }
        if (!await db.Secrets.AnyAsync(s => s.Id == existing, ct))
        {
            throw Invalid("secret_not_found", $"The secret of {key} does not exist.", "secrets");
        }
        return existing;
    }

    internal static string OwnerDescription(McpServer server, string key) => $"MCP server {server.Id}: {key}";

    private async Task<bool> IsOwnedAsync(McpServer server, Guid secretId, CancellationToken ct)
    {
        var prefix = $"MCP server {server.Id}:";
        return await db.Secrets.AnyAsync(s => s.Id == secretId && s.Description != null && s.Description.StartsWith(prefix), ct);
    }

    private static HashSet<Guid> OwnedSecretIds(McpServer server) =>
        [.. server.SecretEnv.Values, .. server.SecretHeaders.Values, .. server.OAuthTokenSecretId is { } id ? [id] : Array.Empty<Guid>()];

    private async Task DeleteUnusedOwnedSecretsAsync(McpServer server, HashSet<Guid> before, CancellationToken ct)
    {
        var still = db.Entry(server).State == EntityState.Detached ? [] : OwnedSecretIds(server);
        foreach (var id in before.Except(still))
        {
            await DeleteOwnedAsync(server, id, ct);
        }
    }

    private async Task DeleteOwnedAsync(McpServer server, Guid id, CancellationToken ct)
    {
        if (!await IsOwnedAsync(server, id, ct))
        {
            return;
        }
        try
        {
            await secrets.DeleteAsync(id, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "secret_in_use")
        {
            // Another server picked the same secret.
        }
    }

    private async Task<string> SecretNameAsync(string serverName, string key, CancellationToken ct)
    {
        var slug = new StringBuilder("MCP_");
        foreach (var c in (serverName + "_" + key).ToUpperInvariant())
        {
            slug.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }
        var name = slug.ToString();
        name = name.Length > 100 ? name[..100] : name;
        var candidate = name;
        for (var i = 2; await db.Secrets.AnyAsync(s => s.Name == candidate, ct); i++)
        {
            candidate = $"{name}_{i}";
        }
        return candidate;
    }

    private static string Reach(McpServer s) =>
        $"{s.Transport}|{s.Command}|{string.Join('\u0001', s.Args)}|{s.Url}";

    private static OtomoException Invalid(string code, string message, string field)
    {
        var error = OtomoException.Validation(code, message);
        error.Details["field"] = field;
        return error;
    }
}
