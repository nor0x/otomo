using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence;
using Otomo.Runtime.Browser;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Endpoints;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>The driver lease as the live view shows it; <c>UserName</c> names the user who drives.</summary>
public sealed record BrowserLeaseDto(BrowserDriver Driver, Guid? UserId, string? UserName, DateTimeOffset? Since, int IdleTimeoutSeconds);

/// <summary>
/// An agent's browser (spec 10 §7): its configured mode, whether the sandbox runs it (from the running sandbox only:
/// reading the state never starts anything), its tabs and the lease. <c>Available</c> is null while the sandbox does
/// not run, false when its image has no browser.
/// </summary>
public sealed record BrowserStatusDto(Guid SandboxId, Guid AgentId, BrowserMode Mode, bool? Available, bool Running, IReadOnlyList<BrowserTab> Tabs, BrowserLeaseDto Lease);

/// <summary>The URL bar of the live view: opens <c>Url</c> (http or https) in the active tab, or in <c>TabId</c>.</summary>
public sealed record BrowserNavigateDto(string Url, string? TabId);

/// <summary>The live view's tab strip: <c>Op</c> is <c>new</c> (with an optional <c>Url</c>), <c>activate</c> or <c>close</c> (with <c>TabId</c>).</summary>
public sealed record BrowserTabsDto(string Op, string? TabId, string? Url);

/// <summary>"Screenshot" in the live view (BR-08): the visible area of the active tab, or of <c>TabId</c>; <c>FullPage</c> takes the whole page.</summary>
public sealed record BrowserSaveScreenshotDto(bool? FullPage, string? TabId);

/// <summary>
/// A screenshot saved into the sandbox: <c>Path</c> is relative to the workspace (<c>screenshots/screenshot-….png</c>),
/// like a download's; <c>Url</c> and <c>Title</c> are the page's when it was taken.
/// </summary>
public sealed record BrowserSavedScreenshotDto(string Path, long SizeBytes, string? Url, string? Title, DateTimeOffset TakenAt);

/// <summary>The browser of a sandbox's agent: state and the driver lease (spec 10 §6.1, BR-04).</summary>
internal static partial class SandboxEndpoints
{
    private static void MapBrowserEndpoints(IEndpointRouteBuilder app, RouteGroupBuilder sandboxes)
    {
        app.Map("/ws/sandboxes/{id:guid}/screen", ScreenAsync).ExcludeFromDescription();
        var browser = sandboxes.MapGroup("/{id:guid}/browser").WithTags("Browser");
        browser.MapGet("", BrowserStateAsync).WithName("Browser_GetState").ProducesProblem(StatusCodes.Status404NotFound);
        browser.MapPost("/takeover", TakeOverAsync).WithName("Browser_TakeOver")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapPost("/giveback", GiveBackAsync).WithName("Browser_GiveBack")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapGet("/screenshot", ScreenshotAsync).WithName("Browser_Screenshot")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapPost("/screenshots", SaveScreenshotAsync).WithName("Browser_SaveScreenshot")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapPost("/navigate", UserNavigateAsync).WithName("Browser_Navigate")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapPost("/tabs", UserTabsAsync).WithName("Browser_Tabs")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        browser.MapPost("/reset-profile", ResetProfileAsync).WithName("Browser_ResetProfile")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<BrowserStatusDto>> BrowserStateAsync(Guid id, OtomoDbContext db, SandboxManager manager, IBrowserLeaseService leases, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        var mode = await BrowserModeAsync(db, row, ct);
        bool? available = null;
        var running = false;
        IReadOnlyList<BrowserTab> tabs = [];
        if (manager.TryGetLiveSession(id) is { } session)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var state = await session.Browser.StateAsync(timeout.Token);
                (available, running, tabs) = (true, state.Running, state.Tabs);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "browser_unavailable")
            {
                available = false;
            }
            catch (Exception ex) when (ex is OtomoException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Not answering right now: shown as not running.
            }
        }
        return TypedResults.Ok(new BrowserStatusDto(id, row.AgentId!.Value, mode, available, running, tabs, await LeaseDtoAsync(db, leases, row.AgentId!.Value, ct)));
    }

    private static async Task<Ok<BrowserLeaseDto>> TakeOverAsync(Guid id, OtomoDbContext db, IWorkspaceContext workspace, IBrowserLeaseService leases, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        await RequireBrowserAsync(db, row, ct);
        await leases.TakeOverAsync(row.AgentId!.Value, CurrentUser(workspace), ct);
        return TypedResults.Ok(await LeaseDtoAsync(db, leases, row.AgentId!.Value, ct));
    }

    private static async Task<Ok<BrowserLeaseDto>> GiveBackAsync(Guid id, OtomoDbContext db, IWorkspaceContext workspace, IBrowserLeaseService leases, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        if (!await leases.GiveBackAsync(row.AgentId!.Value, CurrentUser(workspace), ct))
        {
            throw OtomoException.Conflict("lease_not_held", "You are not driving this browser.");
        }
        return TypedResults.Ok(await LeaseDtoAsync(db, leases, row.AgentId!.Value, ct));
    }

    /// <summary>
    /// A fresh screenshot of the active tab ("Show last screenshot" for headless agents, §7). Needs no lease: it only
    /// looks. It never starts the sandbox or the browser (<c>409 browser_not_running</c>).
    /// </summary>
    private static async Task<IResult> ScreenshotAsync(Guid id, HttpContext http, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        await RequireBrowserAsync(db, row, ct);
        var session = manager.TryGetLiveSession(id);
        if (session is null || !(await session.Browser.StateAsync(ct)).Running)
        {
            throw OtomoException.Conflict("browser_not_running", "The browser is not running. It starts with the agent's next browser tool call.");
        }
        var png = await session.Browser.ScreenshotAsync(new BrowserScreenshotRequest(), ct);
        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(png, "image/png");
    }

    /// <summary>Where saved screenshots go, inside the workspace (§7, BR-08).</summary>
    internal const string ScreenshotsFolder = "screenshots";

    /// <summary>
    /// "Screenshot" in the live view (§7, BR-08): takes a fresh PNG of the active tab (or <c>tabId</c>) and saves it to
    /// <c>workspace/screenshots/screenshot-&lt;UTC time&gt;.png</c>, adding <c>-2</c>, <c>-3</c>, … when the name is taken.
    /// Like the screenshot above it needs no lease (it only looks, so it works while the agent drives) and never starts
    /// the sandbox or the browser. It is the user's own action: the agent's approval rules do not apply.
    /// </summary>
    private static async Task<Created<BrowserSavedScreenshotDto>> SaveScreenshotAsync(Guid id, BrowserSaveScreenshotDto? body, OtomoDbContext db,
        SandboxManager manager, TimeProvider time, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        await RequireBrowserAsync(db, row, ct);
        var session = manager.TryGetLiveSession(id);
        var state = session is null ? null : await session.Browser.StateAsync(ct);
        if (session is null || state is not { Running: true })
        {
            throw OtomoException.Conflict("browser_not_running", "The browser is not running. It starts with the agent's next browser tool call.");
        }
        manager.Touch(id);
        var tabId = string.IsNullOrEmpty(body?.TabId) ? null : body.TabId;
        var png = await session.Browser.ScreenshotAsync(new BrowserScreenshotRequest { TabId = tabId, FullPage = body?.FullPage == true ? true : null }, ct);
        var takenAt = time.GetUtcNow();
        var tab = state.Tabs.FirstOrDefault(t => tabId is null ? t.Active : t.Id == tabId) ?? (tabId is null ? state.Tabs.FirstOrDefault() : null);

        var stem = "screenshot-" + takenAt.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (var attempt = 1; attempt <= 100; attempt++)
        {
            var name = attempt == 1 ? $"{stem}.png" : $"{stem}-{attempt}.png";
            var relative = $"{ScreenshotsFolder}/{name}";
            var full = $"{SandboxdApi.WorkspacePath}/{relative}";
            if (await FileExistsAsync(session, full, ct))
            {
                continue;
            }
            await using (var content = new MemoryStream(png, writable: false))
            {
                await session.WriteFileAsync(full, content, "0644", ct);
            }
            var location = $"/api/sandboxes/{id}/files/content?path={Uri.EscapeDataString(full)}";
            return TypedResults.Created(location, new BrowserSavedScreenshotDto(relative, png.LongLength, tab?.Url, tab?.Title, takenAt));
        }
        throw OtomoException.Conflict("screenshot_name_taken", "Too many screenshots in the same second. Try again.");
    }

    private static async Task<bool> FileExistsAsync(Otomo.Sandbox.ISandboxSession session, string path, CancellationToken ct)
    {
        try
        {
            await session.StatAsync(path, ct);
            return true;
        }
        catch (OtomoException ex) when (ex.ErrorCode == "file_not_found" || ex.StatusCode == 404)
        {
            return false;
        }
    }

    /// <summary>The URL bar (§7): only for the user who drives. It is the user's own action, not the agent's tool call.</summary>
    private static async Task<Ok<BrowserNavigateResult>> UserNavigateAsync(Guid id, BrowserNavigateDto body, OtomoDbContext db, SandboxManager manager,
        IBrowserLeaseService leases, IWorkspaceContext workspace, CancellationToken ct)
    {
        if (!Uri.TryCreate(body.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            throw OtomoException.Validation("invalid_url", "Enter a full http or https address.");
        }
        var session = await DrivingSessionAsync(id, db, manager, leases, workspace, ct);
        return TypedResults.Ok(await session.Browser.NavigateAsync(new BrowserNavigateRequest { Url = url.AbsoluteUri, TabId = body.TabId }, ct));
    }

    /// <summary>The tab strip (§7): only for the user who drives.</summary>
    private static async Task<Ok<BrowserTabsResult>> UserTabsAsync(Guid id, BrowserTabsDto body, OtomoDbContext db, SandboxManager manager,
        IBrowserLeaseService leases, IWorkspaceContext workspace, CancellationToken ct)
    {
        if (body.Op is not ("new" or "activate" or "close") || (body.Op != "new" && string.IsNullOrEmpty(body.TabId)))
        {
            throw OtomoException.Validation("invalid_tab_op", "Use new, or activate or close with a tab id.");
        }
        if (body.Url is { } address && (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")))
        {
            throw OtomoException.Validation("invalid_url", "Enter a full http or https address.");
        }
        var session = await DrivingSessionAsync(id, db, manager, leases, workspace, ct);
        return TypedResults.Ok(await session.Browser.TabsAsync(new BrowserTabsRequest { Op = body.Op, TabId = body.TabId, Url = body.Url }, ct));
    }

    /// <summary>
    /// "Reset browser profile" (§6.2, BR-07): stops the browser and deletes the profile folder — cookies, logins, site
    /// data — and nothing else, through the sandbox session (starting the sandbox if needed). The next browser step
    /// starts with an empty profile. Refused while an agent step uses the browser (<c>409 browser_busy</c>).
    /// </summary>
    private static async Task<NoContent> ResetProfileAsync(Guid id, OtomoDbContext db, SandboxManager manager, IBrowserLeaseService leases, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        if (leases.Get(row.AgentId!.Value).Driver == BrowserDriver.Agent)
        {
            throw OtomoException.Conflict("browser_busy", "The agent is using the browser. Try again when its browser step is done.");
        }
        var session = await SessionAsync(db, manager, id, ct);
        try
        {
            await session.Browser.StopAsync(ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "browser_unavailable")
        {
            // An image without a browser can still have a profile from an earlier template.
        }
        try
        {
            await session.DeleteFileAsync(BrowserApi.ProfilePath, recursive: true, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
        {
            // Nothing to delete.
        }
        return TypedResults.NoContent();
    }

    /// <summary>The running sandbox, when the caller holds the lease (input from the live view counts as activity).</summary>
    private static async Task<Otomo.Sandbox.ISandboxSession> DrivingSessionAsync(Guid id, OtomoDbContext db, SandboxManager manager, IBrowserLeaseService leases,
        IWorkspaceContext workspace, CancellationToken ct)
    {
        var row = await FindAsync(db, id, ct);
        await RequireBrowserAsync(db, row, ct);
        var userId = CurrentUser(workspace);
        if (!leases.IsHeldBy(row.AgentId!.Value, userId))
        {
            throw OtomoException.Conflict("lease_not_held", "Take control of the browser first.");
        }
        leases.Touch(row.AgentId!.Value, userId);
        return manager.TryGetLiveSession(id)
            ?? throw OtomoException.Conflict("browser_not_running", "The browser is not running.");
    }

    /// <summary>
    /// <c>/ws/sandboxes/{id}/screen</c> (§5.3): starts the agent's headful browser if needed and relays the screen
    /// stream. Frames go to every viewer; input goes to the sandbox only from the user who holds the lease, checked
    /// per message here (D17), and counts as their activity for the idle release.
    /// </summary>
    private static async Task ScreenAsync(Guid id, HttpContext http, OtomoDbContext db, SandboxManager manager, IBrowserLeaseService leases,
        IWorkspaceContext workspace, IConfiguration configuration, CancellationToken ct)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await Problems.Result(400, "websocket_required", "WebSocket required", "Open this endpoint as a WebSocket.").ExecuteAsync(http);
            return;
        }
        if (!IsAllowedOrigin(http, configuration))
        {
            await Problems.Result(403, "origin_not_allowed", "Origin not allowed", "The live view opens only from otomo's own pages.").ExecuteAsync(http);
            return;
        }
        Guid agentId, userId;
        WebSocket upstream;
        try
        {
            userId = CurrentUser(workspace);
            var row = await FindAsync(db, id, ct);
            agentId = row.AgentId!.Value;
            if (await RequireBrowserAsync(db, row, ct) != BrowserMode.Headful)
            {
                throw OtomoException.Conflict("browser_headless", "This agent's browser is headless and has no live view. Show its last screenshot instead.");
            }
            var session = await SessionAsync(db, manager, id, ct);
            await session.Browser.StartAsync(BrowserModes.Headful, ct);
            upstream = await session.Browser.ConnectScreenAsync(ct);
        }
        catch (OtomoException ex)
        {
            await Problems.Result(ex.StatusCode, ex.ErrorCode, "Live view unavailable", ex.Message).ExecuteAsync(http);
            return;
        }
        using (upstream)
        using (manager.Attach(id))
        using (var downstream = await http.WebSockets.AcceptWebSocketAsync())
        {
            await WebSocketRelay.RunAsync(downstream, upstream, () => manager.Touch(id), type =>
            {
                if (type != WebSocketMessageType.Text || !leases.IsHeldBy(agentId, userId))
                {
                    return false;
                }
                leases.Touch(agentId, userId);
                return true;
            }, http.RequestAborted);
        }
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static Guid CurrentUser(IWorkspaceContext workspace) =>
        workspace.UserId ?? throw new OtomoException("user_required", "Only users can drive the browser.", 403);

    private static async Task<BrowserMode> BrowserModeAsync(OtomoDbContext db, Sandbox row, CancellationToken ct)
    {
        var config = await db.Agents.Where(a => a.Id == row.AgentId!.Value)
            .Join(db.AgentVersions, a => a.CurrentVersionId, v => v.Id, (a, v) => v.Config).FirstOrDefaultAsync(ct);
        return config?.Browser.Mode ?? BrowserMode.Off;
    }

    /// <summary>The agent's browser must be on (its sandbox too, which the browser needs).</summary>
    private static async Task<BrowserMode> RequireBrowserAsync(OtomoDbContext db, Sandbox row, CancellationToken ct)
    {
        var mode = await BrowserModeAsync(db, row, ct);
        if (mode == BrowserMode.Off)
        {
            throw OtomoException.Conflict("browser_disabled", "This agent's browser is turned off. Turn it on in the agent's settings.");
        }
        return mode;
    }

    private static async Task<BrowserLeaseDto> LeaseDtoAsync(OtomoDbContext db, IBrowserLeaseService leases, Guid agentId, CancellationToken ct)
    {
        var lease = leases.Get(agentId);
        string? name = null;
        if (lease.UserId is { } userId)
        {
            name = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
        }
        return new BrowserLeaseDto(lease.Driver, lease.UserId, name, lease.Since, (int)leases.IdleTimeout.TotalSeconds);
    }
}
