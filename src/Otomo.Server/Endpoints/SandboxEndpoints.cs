using System.Net.WebSockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Endpoints;

using Sandbox = Otomo.Core.Entities.Sandbox;

public sealed record SandboxEngineDto(string Provider, string Status, string? Version, string? Endpoint, string? Error);

public sealed record SandboxDto(
    Guid Id,
    Guid AgentId,
    string AgentName,
    SandboxStatus Status,
    Guid TemplateId,
    string? TemplateName,
    bool UpdateAvailable,
    SandboxResources Resources,
    DateTimeOffset? LastActiveAt,
    long? VolumeSizeBytes,
    string? LastErrorCode,
    string? LastErrorMessage);

/// <summary>A sandbox with debug details: capabilities (when it runs), host port, image and revision.</summary>
public sealed record SandboxDetailDto(
    SandboxDto Sandbox,
    IReadOnlyList<string>? Capabilities,
    int? HostPort,
    string? ImageTag,
    string TemplateRevision,
    string? CurrentTemplateRevision,
    bool Live);

public sealed record SandboxFileDto(string Path, string Name, string Type, long Size, string Mode, DateTimeOffset ModifiedAt);

public sealed record SandboxFileListDto(string Path, IReadOnlyList<SandboxFileDto> Entries, bool Truncated);

public sealed record SandboxPortDto(int Port, string? Process, string PreviewPath);

public sealed record SandboxTerminalDto(string Session, string Command, DateTimeOffset CreatedAt, bool Attached);

public sealed record SandboxLogDto(long Id, DateTimeOffset Timestamp, string Level, string Category, string Message, string? Exception);

/// <summary>Sandboxes (spec 09 §5.6, SB-12) and the terminal WebSocket (spec 03 §5.8).</summary>
internal static partial class SandboxEndpoints
{
    /// <summary>Previewed apps are untrusted: an opaque origin keeps them away from otomo's cookies and storage (§6.7).</summary>
    public const string PreviewCsp = "sandbox allow-scripts allow-forms allow-popups allow-modals";

    /// <summary>Sandbox files served inline get no scripts at all.</summary>
    public const string FileCsp = "sandbox; default-src 'none'; img-src 'self' data:; media-src 'self'; style-src 'unsafe-inline'";

    public const long MaxFileContentBytes = 50L * 1024 * 1024;

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Host", "Content-Length",
    };

    /// <summary>Request headers of otomo itself: never forwarded to an app in the sandbox.</summary>
    private static readonly HashSet<string> PrivateRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie", "Authorization", CsrfHeader, "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host",
    };

    private const string CsrfHeader = "X-Otomo-Client";

    public static void MapSandboxEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/sandbox/engine", EngineAsync).WithTags("Sandboxes").WithName("Sandboxes_Engine");

        var sandboxes = app.MapGroup("/api/sandboxes").WithTags("Sandboxes");
        sandboxes.MapGet("", ListAsync).WithName("Sandboxes_List");
        sandboxes.MapGet("/{id:guid}", GetAsync).WithName("Sandboxes_Get").ProducesProblem(StatusCodes.Status404NotFound);
        foreach (var (route, command) in new[] { ("start", SandboxCommand.Start), ("stop", SandboxCommand.Stop), ("restart", SandboxCommand.Restart), ("rebuild", SandboxCommand.Rebuild) })
        {
            sandboxes.MapPost($"/{{id:guid}}/{route}", (Guid id, OtomoDbContext db, SandboxEngine engine, SandboxCommands commands, CancellationToken ct) =>
                    CommandAsync(id, command, db, engine, commands, ct))
                .WithName("Sandboxes_" + command)
                .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        }
        sandboxes.MapDelete("/{id:guid}/data", DeleteDataAsync).WithName("Sandboxes_DeleteData")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapGet("/{id:guid}/files", ListFilesAsync).WithName("Sandboxes_ListFiles")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapGet("/{id:guid}/files/content", ReadFileAsync).WithName("Sandboxes_ReadFile")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapPut("/{id:guid}/files/content", WriteFileAsync).WithName("Sandboxes_WriteFile")
            .Accepts<Stream>("application/octet-stream", "*/*") // the bytes are stored as they are, whatever their type
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapGet("/{id:guid}/terminals", ListTerminalsAsync).WithName("Sandboxes_ListTerminals")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapDelete("/{id:guid}/terminals/{session}", KillTerminalAsync).WithName("Sandboxes_KillTerminal")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapGet("/{id:guid}/ports", ListPortsAsync).WithName("Sandboxes_ListPorts")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        sandboxes.MapGet("/{id:guid}/logs", LogsAsync).WithName("Sandboxes_Logs").ProducesProblem(StatusCodes.Status404NotFound);
        sandboxes.MapPost("/{id:guid}/export", ExportAsync).WithName("Sandboxes_Export")
            .Produces(StatusCodes.Status200OK, contentType: "application/x-tar")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        MapBrowserEndpoints(app, sandboxes);

        // Port preview (§6.7): any method, HTTP and WebSocket. Not in the OpenAPI document: it serves the app's own API.
        sandboxes.Map("/{id:guid}/ports/{port:int}/{**path}", PreviewAsync).ExcludeFromDescription();

        app.Map("/ws/sandboxes/{id:guid}/terminal", TerminalAsync).ExcludeFromDescription();
    }

    // ---- engine, list, detail, commands ---------------------------------------------------------------------------

    private static async Task<Ok<SandboxEngineDto>> EngineAsync(SandboxEngine engine, CancellationToken ct)
    {
        var status = await engine.RefreshAsync(ct);
        return TypedResults.Ok(new SandboxEngineDto(status.Provider, status.Status, status.Version, status.Endpoint, status.Error));
    }

    private static async Task<Ok<List<SandboxDto>>> ListAsync(Guid? agentId, OtomoDbContext db, ISandboxProvider provider, CancellationToken ct)
    {
        // Account sandboxes (spec 28 §6.6) are not listed.
        var query = db.Sandboxes.AsNoTracking().Where(s => s.Purpose == SandboxPurpose.Agent);
        if (agentId is { } agent)
        {
            query = query.Where(s => s.AgentId == agent);
        }
        var rows = await query.ToListAsync(ct);
        var result = new List<SandboxDto>();
        foreach (var row in rows)
        {
            result.Add(await ToDtoAsync(db, provider, row, ct));
        }
        return TypedResults.Ok(result.OrderBy(s => s.AgentName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static async Task<Ok<SandboxDetailDto>> GetAsync(Guid id, OtomoDbContext db, ISandboxProvider provider, SandboxManager manager, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        var dto = await ToDtoAsync(db, provider, row, ct);
        IReadOnlyList<string>? capabilities = null;
        if (manager.TryGetLiveSession(id) is { } session)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                capabilities = (await session.HealthAsync(timeout.Token)).Capabilities;
            }
            catch (Exception ex) when (ex is OtomoException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Not answering right now; the reaper notices.
            }
        }
        var current = await db.SandboxTemplates.Where(t => t.Id == row.TemplateId).Select(t => t.Revision).FirstOrDefaultAsync(ct);
        return TypedResults.Ok(new SandboxDetailDto(dto, capabilities, row.HostPort, row.ImageTag, row.TemplateRevision, current, manager.IsLive(id)));
    }

    private static async Task<Accepted> CommandAsync(Guid id, SandboxCommand command, OtomoDbContext db, SandboxEngine engine, SandboxCommands commands,
        CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        if (command != SandboxCommand.Stop)
        {
            await RequireEnabledAsync(db, row, ct);
        }
        await engine.RequireAvailableAsync(ct);
        commands.Run(id, command);
        return TypedResults.Accepted((string?)null);
    }

    private static async Task<NoContent> DeleteDataAsync(Guid id, OtomoDbContext db, SandboxEngine engine, SandboxManager manager, CancellationToken ct)
    {
        await FindAsync(db, id, ct);
        await engine.RequireAvailableAsync(ct);
        await manager.DeleteDataAsync(id, ct);
        return TypedResults.NoContent();
    }

    // ---- files ----------------------------------------------------------------------------------------------------

    private static async Task<Ok<SandboxFileListDto>> ListFilesAsync(Guid id, string? path, int? depth, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var session = await SessionAsync(db, manager, id, ct);
        var target = string.IsNullOrWhiteSpace(path) ? SandboxdApi.WorkspacePath : path;
        var listing = await session.ListAsync(target, Math.Clamp(depth ?? 1, 1, 5), null, ct);
        var entries = listing.Entries
            .Select(e => new SandboxFileDto(e.Path, Path.GetFileName(e.Path.TrimEnd('/')), e.Type, e.Size, e.Mode, e.ModifiedAt))
            .OrderBy(e => e.Type == "dir" ? 0 : 1).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return TypedResults.Ok(new SandboxFileListDto(target, entries, listing.Truncated));
    }

    /// <summary>
    /// File content. Sandbox files are untrusted: inline responses get a restrictive CSP and nosniff, and active types
    /// (HTML, SVG, XML, JavaScript) are sent as text so they never run on otomo's origin.
    /// </summary>
    private static async Task ReadFileAsync(Guid id, string path, bool? download, HttpContext http, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var session = await SessionAsync(db, manager, id, ct);
        var stat = await session.StatAsync(path, ct);
        if (stat.Type == "dir")
        {
            throw OtomoException.Validation("is_a_directory", "The path is a folder. Use export to download folders.");
        }
        if (stat.Size > MaxFileContentBytes)
        {
            throw new OtomoException("file_too_large", $"Files above {MaxFileContentBytes / 1024 / 1024} MB cannot be opened here. Use export instead.", 413);
        }
        var content = await session.ReadFileAsync(path, 0, null, ct);
        var name = Path.GetFileName(stat.Path);
        if (!ContentTypes.TryGetContentType(name, out var type))
        {
            type = "application/octet-stream";
        }
        var response = http.Response;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = FileCsp;
        if (download == true)
        {
            response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = name, DispositionType = "attachment" }.ToString();
            response.ContentType = "application/octet-stream";
        }
        else
        {
            response.ContentType = IsActive(type) ? "text/plain; charset=utf-8" : type;
        }
        response.ContentLength = content.Data.Length;
        await response.Body.WriteAsync(content.Data, ct);
    }

    private static bool IsActive(string contentType) =>
        contentType.Contains("html", StringComparison.OrdinalIgnoreCase) || contentType.Contains("svg", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static async Task<NoContent> WriteFileAsync(Guid id, string path, HttpRequest request, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var session = await SessionAsync(db, manager, id, ct);
        await session.WriteFileAsync(path, request.Body, null, ct);
        return TypedResults.NoContent();
    }

    // ---- terminals, ports, logs, export ---------------------------------------------------------------------------

    private static async Task<Ok<List<SandboxTerminalDto>>> ListTerminalsAsync(Guid id, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var session = await SessionAsync(db, manager, id, ct);
        var terminals = await session.ListTerminalsAsync(ct);
        return TypedResults.Ok(terminals.Select(t => new SandboxTerminalDto(t.Session, t.Command, t.CreatedAt, t.Attached)).ToList());
    }

    private static async Task<NoContent> KillTerminalAsync(Guid id, string session, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        RequireSessionName(session);
        var client = await SessionAsync(db, manager, id, ct);
        await client.KillTerminalAsync(session, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<List<SandboxPortDto>>> ListPortsAsync(Guid id, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var session = await SessionAsync(db, manager, id, ct);
        var ports = await session.ListPortsAsync(ct);
        return TypedResults.Ok(ports.Where(p => p.Port != SandboxdApi.Port && p.Port != SandboxdApi.BridgePort)
            .OrderBy(p => p.Port).Select(p => new SandboxPortDto(p.Port, p.Process, $"/api/sandboxes/{id}/ports/{p.Port}/")).ToList());
    }

    private static async Task<Ok<CursorPage<SandboxLogDto>>> LogsAsync(Guid id, int? limit, string? cursor, OtomoDbContext db, CancellationToken ct)
    {
        await FindAsync(db, id, ct);
        var page = PageRequest.From(limit, cursor);
        var query = db.LogEvents.AsNoTracking().Where(e => e.SandboxId == id);
        if (page.After is { } after)
        {
            query = query.Where(e => e.Id < after.SortKey);
        }
        var rows = await query.OrderByDescending(e => e.Id).Take(page.Limit + 1).ToListAsync(ct);
        return TypedResults.Ok(page.ToPage(rows, e => new Cursor(e.Id, Guid.Empty),
            e => new SandboxLogDto(e.Id, e.Timestamp, e.Level.ToString(), e.Category, e.Message, e.Exception)));
    }

    /// <summary>A tar of <c>/home/agent</c> (spec 20 §6.4). It may contain CLI credentials; the UI says so.</summary>
    private static async Task ExportAsync(Guid id, HttpContext http, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        var slug = await db.Agents.Where(a => a.Id == row.AgentId).Select(a => a.Slug).FirstOrDefaultAsync(ct) ?? "sandbox";
        var session = await SessionAsync(db, manager, id, ct);
        await using var tar = await session.DownloadArchiveAsync(SandboxdApi.HomePath, ct);
        http.Response.ContentType = "application/x-tar";
        http.Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = $"{slug}-sandbox.tar", DispositionType = "attachment" }.ToString();
        await tar.CopyToAsync(http.Response.Body, ct);
    }

    // ---- terminal WebSocket and port preview ----------------------------------------------------------------------

    /// <summary>
    /// <c>/ws/sandboxes/{id}/terminal?session=&amp;cols=&amp;rows=</c>: ensures the sandbox runs and relays frames to sandboxd
    /// (§5.3). A browser must come from otomo's own origin (or an allowed one), so other sites cannot open a terminal.
    /// A session registered in <see cref="TerminalLaunches"/> (external CLI sign-in or resume, spec 08) starts the command the
    /// server chose; after a sign-in terminal closes, the agent's CLI status is checked again.
    /// </summary>
    private static async Task TerminalAsync(Guid id, string? session, int? cols, int? rows, HttpContext http, OtomoDbContext db, SandboxManager manager,
        IConfiguration configuration, TerminalLaunches launches, IServiceScopeFactory scopes, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await Problems.Result(400, "websocket_required", "WebSocket required", "Open this endpoint as a WebSocket.").ExecuteAsync(http);
            return;
        }
        if (!IsAllowedOrigin(http, configuration))
        {
            await Problems.Result(403, "origin_not_allowed", "Origin not allowed", "Terminals open only from otomo's own pages.").ExecuteAsync(http);
            return;
        }
        var name = string.IsNullOrWhiteSpace(session) ? "main" : session;
        WebSocket upstream;
        TerminalLaunch? launch = null;
        try
        {
            RequireSessionName(name);
            ISandboxSession client;
            if (await db.Sandboxes.AsNoTracking().Where(s => s.Id == id && s.Purpose == SandboxPurpose.CliAccount).Select(s => s.CliAccountId).FirstOrDefaultAsync(ct)
                is { } accountId)
            {
                // A CLI account's sandbox opens only for its sign-in (spec 28 §6.6).
                launch = launches.Take(id, name);
                if (launch?.CliAccountId != accountId)
                {
                    throw OtomoException.NotFound("sandbox_not_found", "The sandbox does not exist.");
                }
                client = await manager.EnsureRunningAsync(id, recreate: false, ct);
            }
            else
            {
                client = await SessionAsync(db, manager, id, ct);
                launch = launches.Take(id, name);
            }
            upstream = await client.ConnectTerminalAsync(name, Math.Clamp(cols ?? 80, 10, 500), Math.Clamp(rows ?? 24, 5, 200), launch?.Command, launch?.EnvFiles, ct);
        }
        catch (OtomoException ex)
        {
            await Problems.Result(ex.StatusCode, ex.ErrorCode, "Terminal unavailable", ex.Message).ExecuteAsync(http);
            return;
        }
        using (upstream)
        using (manager.Attach(id))
        using (var downstream = await http.WebSockets.AcceptWebSocketAsync())
        {
            await WebSocketRelay.RunAsync(downstream, upstream, () => manager.Touch(id), http.RequestAborted);
        }
        if (launch is { Purpose: TerminalPurpose.SignIn, AgentId: { } agentId })
        {
            await RecheckCliAsync(agentId, scopes, loggers.CreateLogger(typeof(SandboxEndpoints)));
        }
        else if (launch is { Purpose: TerminalPurpose.SignIn, CliAccountId: { } signedInAccount })
        {
            await http.RequestServices.GetRequiredService<Otomo.Server.CliAccounts.CliAccountService>().RecheckAsync(signedInAccount);
        }
    }

    /// <summary>Checks an external agent's CLI again after its sign-in terminal closed (spec 08 §6.1 step 3).</summary>
    internal static async Task RecheckCliAsync(Guid agentId, IServiceScopeFactory scopes, ILogger log)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var status = await scope.ServiceProvider.GetRequiredService<Otomo.ExternalHarness.ExternalCliStatusService>().CheckAsync(agentId, timeout.Token);
            log.LogInformation("External CLI of agent {AgentId} checked after sign-in: installed {Installed}, signed in {SignedIn}", agentId, status.Installed, status.SignedIn);
        }
        catch (Exception ex) when (ex is OtomoException or OperationCanceledException)
        {
            log.LogWarning("Checking the external CLI of agent {AgentId} after sign-in failed: {Error}", agentId, ex.Message);
        }
    }

    private static async Task PreviewAsync(Guid id, int port, string? path, HttpContext http, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        if (port is < 1 or > 65535 || port == SandboxdApi.Port || port == SandboxdApi.BridgePort)
        {
            await Problems.Result(400, "invalid_port", "Invalid port", "This port cannot be previewed.").ExecuteAsync(http);
            return;
        }
        if (string.IsNullOrEmpty(path) && !(http.Request.Path.Value ?? "").EndsWith('/'))
        {
            // The app's relative links resolve against the trailing slash.
            http.Response.Redirect($"/api/sandboxes/{id}/ports/{port}/{http.Request.QueryString}");
            return;
        }
        ISandboxSession session;
        try
        {
            session = await SessionAsync(db, manager, id, ct);
        }
        catch (OtomoException ex)
        {
            await Problems.Result(ex.StatusCode, ex.ErrorCode, "Preview unavailable", ex.Message).ExecuteAsync(http);
            return;
        }
        var target = "/" + (path ?? "") + http.Request.QueryString;
        if (http.WebSockets.IsWebSocketRequest)
        {
            var protocols = http.WebSockets.WebSocketRequestedProtocols;
            using var upstream = await session.ConnectProxyWebSocketAsync(port, target, [.. protocols], ct);
            using var downstream = await http.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
            await WebSocketRelay.RunAsync(downstream, upstream, () => manager.Touch(id), http.RequestAborted);
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), target);
        if (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count > 0)
        {
            request.Content = new StreamContent(http.Request.Body);
        }
        foreach (var (key, values) in http.Request.Headers)
        {
            if (HopByHop.Contains(key) || PrivateRequestHeaders.Contains(key))
            {
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(key, (IEnumerable<string?>)values))
            {
                request.Content?.Headers.TryAddWithoutValidation(key, (IEnumerable<string?>)values);
            }
        }
        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await session.ProxyAsync(port, request, ct);
        }
        catch (OtomoException ex)
        {
            await Problems.Result(ex.StatusCode, ex.ErrorCode, "Preview unavailable", ex.Message).ExecuteAsync(http);
            return;
        }
        using (upstreamResponse)
        {
            var response = http.Response;
            response.StatusCode = (int)upstreamResponse.StatusCode;
            foreach (var (key, values) in upstreamResponse.Headers.Concat(upstreamResponse.Content.Headers))
            {
                if (HopByHop.Contains(key) || key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                response.Headers[key] = values.ToArray();
            }
            response.Headers.ContentSecurityPolicy = PreviewCsp;
            response.Headers.XContentTypeOptions = "nosniff";
            if (upstreamResponse.Content.Headers.ContentLength is { } length)
            {
                response.ContentLength = length;
            }
            await using var body = await upstreamResponse.Content.ReadAsStreamAsync(ct);
            await body.CopyToAsync(response.Body, ct);
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static async Task<Sandbox> FindAsync(OtomoDbContext db, Guid id, CancellationToken ct) =>
        await db.Sandboxes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.Purpose == SandboxPurpose.Agent, ct)
        ?? throw OtomoException.NotFound("sandbox_not_found", "The sandbox does not exist.");

    /// <summary>Starts the sandbox if needed (opening the file browser or a terminal is a use) and returns its session.</summary>
    private static async Task<ISandboxSession> SessionAsync(OtomoDbContext db, SandboxManager manager, Guid id, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        if (manager.TryGetLiveSession(id) is { } live)
        {
            return live;
        }
        await RequireEnabledAsync(db, row, ct);
        return await manager.EnsureRunningAsync(id, recreate: false, ct);
    }

    private static async Task RequireEnabledAsync(OtomoDbContext db, Sandbox row, CancellationToken ct)
    {
        var enabled = await db.Agents.Where(a => a.Id == row.AgentId)
            .Join(db.AgentVersions, a => a.CurrentVersionId, v => v.Id, (a, v) => v.Config).FirstOrDefaultAsync(ct);
        if (enabled?.Sandbox.Enabled != true)
        {
            throw OtomoException.Conflict("sandbox_disabled", "This agent's sandbox is turned off. Turn it on in the agent's settings.");
        }
    }

    private static async Task<SandboxDto> ToDtoAsync(OtomoDbContext db, ISandboxProvider provider, Sandbox row, CancellationToken ct)
    {
        var agentName = await db.Agents.Where(a => a.Id == row.AgentId).Select(a => a.Name).FirstOrDefaultAsync(ct) ?? "";
        var template = await db.SandboxTemplates.Where(t => t.Id == row.TemplateId).Select(t => new { t.Name, t.Revision }).FirstOrDefaultAsync(ct);
        var update = row.Status != SandboxStatus.None && template is not null && row.TemplateRevision.Length > 0 && row.TemplateRevision != template.Revision;
        long? size = null;
        if (row.Status != SandboxStatus.None)
        {
            try
            {
                size = await provider.GetVolumeSizeAsync(row, ct);
            }
            catch (OtomoException)
            {
                // Engine unavailable: no size.
            }
        }
        return new SandboxDto(row.Id, row.AgentId!.Value, agentName, row.Status, row.TemplateId, template?.Name, update, row.Resources, row.LastActiveAt, size,
            row.LastErrorCode, row.LastErrorMessage);
    }

    private static void RequireSessionName(string session)
    {
        if (!SessionName().IsMatch(session))
        {
            throw OtomoException.Validation("invalid_session", "Terminal session names have 1 to 32 letters, digits, dashes or underscores.");
        }
    }

    /// <summary>Same origin as the request, a native app origin or a configured CORS origin; no Origin header (non-browser clients) is fine.</summary>
    internal static bool IsAllowedOrigin(HttpContext http, IConfiguration configuration)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }
        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return OtomoServer.IsAllowedOrigin(origin, configuration.GetSection("Otomo:Cors:AllowedOrigins").Get<string[]>());
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex SessionName();
}
