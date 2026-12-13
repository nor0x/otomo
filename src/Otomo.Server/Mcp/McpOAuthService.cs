using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Mcp;
using Otomo.Persistence;

namespace Otomo.Server.Mcp;

/// <summary>
/// OAuth for remote MCP servers (spec 13 §6.3, MC-06) on top of the SDK's client OAuth support (authorization code + PKCE,
/// dynamic client registration). "Connect" runs the SDK's flow in the background: its authorization step hands the URL to
/// the user and waits for <c>/oauth/callback</c>, whose <c>state</c> is bound to the user and the server and expires after
/// 10 minutes. Tokens (with the registered client) are stored in a secret of kind <c>OAuthToken</c> that the server owns,
/// and refreshed by the SDK; when that fails the server needs a new sign-in (<c>needs_reauth</c>, <c>mcp_auth_required</c>).
/// </summary>
public sealed partial class McpOAuthService(
    IServiceScopeFactory scopes, McpServerStatus status, IMcpClientPool pool, TimeProvider time, ILoggerFactory loggers, IHttpClientFactory httpClients)
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    public const string HttpClientName = "mcp-oauth";
    internal const string SecretKey = "OAUTH";

    private readonly ConcurrentDictionary<string, PendingFlow> _pending = new(StringComparer.Ordinal);
    private readonly ILogger _log = loggers.CreateLogger<McpOAuthService>();

    private sealed record PendingFlow(Guid ServerId, Guid? UserId, DateTimeOffset ExpiresAt, TaskCompletionSource<AuthorizationResult> Result, Task Completion);

    /// <summary>What is stored in the OAuth secret: the SDK's token container (tokens and client registration) and the redirect URI.</summary>
    internal sealed record StoredTokens(string RedirectUri, TokenContainer Tokens);

    /// <summary>
    /// Starts a sign-in and returns the URL to open. <paramref name="headers"/> are the server's plain and secret headers
    /// (resolved by the caller). Throws <c>oauth_not_enabled</c>, <c>oauth_not_required</c> or <c>oauth_failed</c>.
    /// </summary>
    public async Task<string> StartAsync(McpServer server, IReadOnlyDictionary<string, string> headers, Uri redirectUri, Guid? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (server.Transport != McpTransport.Http || server.Auth != McpAuth.OAuth)
        {
            throw OtomoException.Validation("oauth_not_enabled", "Set the server's authentication to OAuth first.");
        }
        PurgeExpired();
        var urlReady = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<AuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new MemoryTokenCache(null);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new ClientOAuthOptions
        {
            RedirectUri = redirectUri,
            DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "otomo" },
            TokenCache = cache,
            AuthorizationCallbackHandler = async (context, token) =>
            {
                var state = QueryHelpers.ParseQuery(context.AuthorizationUri.Query).TryGetValue("state", out var s) ? s.ToString() : "";
                if (state.Length == 0)
                {
                    throw new OtomoException("oauth_failed", "The authorization request has no state.", 502);
                }
                _pending[state] = new PendingFlow(server.Id, userId, time.GetUtcNow() + StateLifetime, result, completion.Task);
                urlReady.TrySetResult(context.AuthorizationUri);
                return await result.Task.WaitAsync(StateLifetime, time, token);
            },
        };
        var serverId = server.Id;
        var name = server.Name;
        var endpoint = new Uri(server.Url!);
        var background = Task.Run(async () =>
        {
            try
            {
                using var lifetime = new CancellationTokenSource(StateLifetime + TimeSpan.FromMinutes(1));
                var transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = endpoint,
                    Name = name,
                    AdditionalHeaders = new Dictionary<string, string>(headers),
                    OAuth = options,
                    TransportMode = HttpTransportMode.AutoDetect,
                }, httpClients.CreateClient(HttpClientName), loggers, ownsHttpClient: true);
                var client = await McpClient.CreateAsync(transport, new McpClientOptions(), loggers, lifetime.Token);
                await using (client)
                {
                    var tools = await client.ListToolsAsync(cancellationToken: lifetime.Token);
                    if (cache.Tokens is { } tokens)
                    {
                        await SaveAsync(serverId, new StoredTokens(redirectUri.ToString(), tokens), McpClientPool.Validate(tools.Select(t => t.ProtocolTool)).Tools, lifetime.Token);
                    }
                }
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }, CancellationToken.None);

        var first = await Task.WhenAny(urlReady.Task, completion.Task, Task.Delay(StartTimeout, time, ct));
        if (first == urlReady.Task)
        {
            return urlReady.Task.Result.ToString();
        }
        ct.ThrowIfCancellationRequested();
        if (first == completion.Task)
        {
            if (completion.Task.Exception?.GetBaseException() is { } error)
            {
                LogStartFailed(_log, name, error.Message);
                throw new OtomoException("oauth_failed", $"The sign-in with '{name}' could not start: {Short(error.Message)}", 502);
            }
            throw OtomoException.Validation("oauth_not_required", $"The server '{name}' did not ask for a sign-in.");
        }
        _ = background;
        throw new OtomoException("oauth_failed", $"The server '{name}' did not answer in time.", 504);
    }

    /// <summary>Completes a sign-in from the redirect. Returns the server's ID; throws <c>oauth_state_invalid</c> or <c>oauth_failed</c>.</summary>
    public async Task<Guid> CompleteAsync(string? code, string? state, string? iss, string? error, Guid? userId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(state) || !_pending.TryRemove(state, out var flow) || flow.ExpiresAt < time.GetUtcNow() || (flow.UserId is { } owner && owner != userId))
        {
            throw OtomoException.Validation("oauth_state_invalid", "This sign-in link is unknown or expired. Start again from the server's settings.");
        }
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
        {
            flow.Result.TrySetException(new OtomoException("oauth_denied", $"The sign-in was not completed ({error ?? "no code"}).", 400));
            await Swallow(flow.Completion);
            throw new OtomoException("oauth_denied", $"The sign-in was not completed ({error ?? "no code"}).", 400);
        }
        flow.Result.TrySetResult(new AuthorizationResult { Code = code, State = state, Iss = iss });
        try
        {
            await flow.Completion.WaitAsync(TimeSpan.FromSeconds(60), time, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var message = ex is TimeoutException ? "The server did not finish the sign-in in time." : Short(ex.GetBaseException().Message);
            status.Failed(flow.ServerId, message);
            throw new OtomoException("oauth_failed", $"The sign-in failed: {message}", 502);
        }
        return flow.ServerId;
    }

    /// <summary>Options for a pooled connection: stored tokens, refreshed by the SDK; never an interactive sign-in.</summary>
    public async Task<ClientOAuthOptions> ClientOptionsAsync(McpServer server, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server.OAuthTokenSecretId is not { } secretId)
        {
            throw new OtomoException("mcp_auth_required", $"Connect the MCP server '{server.Name}' first.", 401);
        }
        StoredTokens stored;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var json = await scope.ServiceProvider.GetRequiredService<ISecretStore>().RevealAsync(secretId, $"MCP server {server.Name} (OAuth)", ct);
            stored = JsonSerializer.Deserialize<StoredTokens>(json, OtomoJson.Options)
                ?? throw new OtomoException("mcp_auth_required", $"Connect the MCP server '{server.Name}' again.", 401);
        }
        var serverId = server.Id;
        var name = server.Name;
        return new ClientOAuthOptions
        {
            RedirectUri = new Uri(stored.RedirectUri),
            TokenCache = new MemoryTokenCache(stored.Tokens, tokens => PersistAsync(serverId, secretId, new StoredTokens(stored.RedirectUri, tokens))),
            AuthorizationCallbackHandler = (_, _) =>
            {
                status.NeedsReauth(serverId);
                throw new OtomoException("mcp_auth_required", $"The MCP server '{name}' needs you to sign in again.", 401);
            },
        };
    }

    /// <summary>Forgets the tokens (<c>DELETE /oauth</c>).</summary>
    public async Task ForgetAsync(Guid serverId, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var server = await db.McpServers.FirstOrDefaultAsync(s => s.Id == serverId, ct)
                ?? throw OtomoException.NotFound("mcp_server_not_found", "The MCP server does not exist.");
            if (server.OAuthTokenSecretId is { } secretId)
            {
                server.OAuthTokenSecretId = null;
                await db.SaveChangesAsync(ct);
                await DeleteOwnedSecretAsync(scope.ServiceProvider, server, secretId, ct);
            }
        }
        await pool.CloseServerAsync(serverId);
        status.Forget(serverId);
    }

    private async Task SaveAsync(Guid serverId, StoredTokens stored, McpToolInfo[] tools, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            var server = await db.McpServers.FirstOrDefaultAsync(s => s.Id == serverId, ct)
                ?? throw OtomoException.NotFound("mcp_server_not_found", "The MCP server was deleted during the sign-in.");
            var json = JsonSerializer.Serialize(stored, OtomoJson.Options);
            if (server.OAuthTokenSecretId is { } existing && await db.Secrets.AnyAsync(s => s.Id == existing, ct))
            {
                await secrets.UpdateValueAsync(existing, json, ct);
            }
            else
            {
                var name = await UniqueSecretNameAsync(db, $"MCP_{McpNameSlug(server.Name)}_OAUTH", ct);
                server.OAuthTokenSecretId = (await secrets.CreateAsync(name, json, SecretKind.OAuthToken, McpServerService.OwnerDescription(server, SecretKey), ct)).Id;
            }
            server.ToolCache = tools;
            server.ToolCacheUpdatedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        await pool.CloseServerAsync(serverId);
        status.Connected(serverId);
        LogConnected(_log, serverId);
    }

    /// <summary>A refreshed token goes back into the secret; a failure to store it is logged, not thrown into the call.</summary>
    private async Task PersistAsync(Guid serverId, Guid secretId, StoredTokens stored)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISecretStore>().UpdateValueAsync(secretId, JsonSerializer.Serialize(stored, OtomoJson.Options), CancellationToken.None);
        }
        catch (OtomoException ex)
        {
            LogPersistFailed(_log, serverId, ex.Message);
        }
    }

    private static async Task DeleteOwnedSecretAsync(IServiceProvider services, McpServer server, Guid secretId, CancellationToken ct)
    {
        var db = services.GetRequiredService<OtomoDbContext>();
        var prefix = $"MCP server {server.Id}:";
        if (await db.Secrets.AnyAsync(s => s.Id == secretId && s.Description != null && s.Description.StartsWith(prefix), ct))
        {
            await services.GetRequiredService<ISecretStore>().DeleteAsync(secretId, ct);
        }
    }

    private static string McpNameSlug(string name) => new([.. name.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

    private static async Task<string> UniqueSecretNameAsync(OtomoDbContext db, string name, CancellationToken ct)
    {
        var candidate = name;
        for (var i = 2; await db.Secrets.AnyAsync(s => s.Name == candidate, ct); i++)
        {
            candidate = $"{name}_{i}";
        }
        return candidate;
    }

    private void PurgeExpired()
    {
        var now = time.GetUtcNow();
        foreach (var (state, flow) in _pending)
        {
            if (flow.ExpiresAt < now && _pending.TryRemove(state, out _))
            {
                flow.Result.TrySetCanceled();
            }
        }
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The flow ended with the denial.
        }
    }

    private static string Short(string message) => message.Length > 300 ? message[..300] + "…" : message;

    /// <summary>The SDK's token cache, kept in memory for one connection and written back to the secret when tokens change.</summary>
    private sealed class MemoryTokenCache(TokenContainer? initial, Func<TokenContainer, Task>? onStore = null) : ITokenCache
    {
        public TokenContainer? Tokens { get; private set; } = initial;

        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Tokens);

        public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            Tokens = tokens;
            if (onStore is not null)
            {
                await onStore(tokens);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP server {ServerId} is connected with OAuth")]
    private static partial void LogConnected(ILogger logger, Guid serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The OAuth sign-in with MCP server {Server} could not start: {Error}")]
    private static partial void LogStartFailed(ILogger logger, string server, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not store refreshed OAuth tokens of MCP server {ServerId}: {Error}")]
    private static partial void LogPersistFailed(ILogger logger, Guid serverId, string error);
}
