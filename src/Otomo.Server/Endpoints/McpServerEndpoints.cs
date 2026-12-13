using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Mcp;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Mcp;

namespace Otomo.Server.Endpoints;

/// <summary>MCP server definitions (spec 13 §5.3, MC-01). Secret values are write-only.</summary>
internal static partial class McpServerEndpoints
{
    /// <summary><c>AgentId</c>: whose sandbox runs a stdio server for the test.</summary>
    public sealed record McpTestRequest(Guid? AgentId = null);

    public static void MapMcpServerEndpoints(this IEndpointRouteBuilder app)
    {
        var servers = app.MapGroup("/api/mcp-servers").WithTags("MCP servers");
        servers.MapGet("", ListAsync).WithName("McpServers_List");
        servers.MapPost("", CreateAsync).WithValidation().WithName("McpServers_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        servers.MapPost("/import", ImportAsync).WithValidation().WithName("McpServers_Import").ProducesProblem(StatusCodes.Status400BadRequest);
        servers.MapGet("/{id:guid}", GetAsync).WithName("McpServers_Get").ProducesProblem(StatusCodes.Status404NotFound);
        servers.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("McpServers_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        servers.MapDelete("/{id:guid}", DeleteAsync).WithName("McpServers_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        MapDiscovery(servers);
    }

    /// <summary>OAuth for remote servers (spec 13 §6.3, MC-06).</summary>
    private static void MapOAuth(RouteGroupBuilder servers)
    {
        servers.MapPost("/{id:guid}/oauth/start", OAuthStartAsync).WithName("McpServers_OAuthStart")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status502BadGateway);
        servers.MapGet("/oauth/callback", OAuthCallbackAsync).WithName("McpServers_OAuthCallback").ExcludeFromDescription();
        servers.MapDelete("/{id:guid}/oauth", OAuthForgetAsync).WithName("McpServers_OAuthForget").ProducesProblem(StatusCodes.Status404NotFound);
    }

    public sealed record OAuthStartResult(string AuthorizationUrl);

    /// <summary>Where the UI shows the result of a sign-in.</summary>
    public const string SettingsPath = "/settings/mcp";

    private static async Task<Ok<OAuthStartResult>> OAuthStartAsync(
        Guid id, HttpContext http, McpServerService service, McpConnectionFactory connections, McpOAuthService oauth,
        Microsoft.Extensions.Options.IOptions<Hosting.OtomoServerOptions> options, CancellationToken ct)
    {
        var server = await service.FindAsync(id, tracking: false, ct);
        var origin = string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl)
            ? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}"
            : options.Value.PublicBaseUrl.TrimEnd('/');
        var redirect = new Uri($"{origin}/api/mcp-servers/oauth/callback");
        var url = await oauth.StartAsync(server, await connections.HeadersAsync(server, ct), redirect, http.User.GetUserId(), ct);
        return TypedResults.Ok(new OAuthStartResult(url));
    }

    private static async Task<RedirectHttpResult> OAuthCallbackAsync(
        HttpContext http, McpOAuthService oauth, string? code = null, string? state = null, string? iss = null, string? error = null)
    {
        try
        {
            var serverId = await oauth.CompleteAsync(code, state, iss, error, http.User.GetUserId(), http.RequestAborted);
            return TypedResults.Redirect($"{SettingsPath}?oauth=connected&server={serverId}");
        }
        catch (Core.OtomoException ex)
        {
            return TypedResults.Redirect($"{SettingsPath}?oauth=error&reason={Uri.EscapeDataString(ex.ErrorCode)}");
        }
    }

    private static async Task<NoContent> OAuthForgetAsync(Guid id, McpServerService service, McpOAuthService oauth, CancellationToken ct)
    {
        await service.FindAsync(id, tracking: false, ct);
        await oauth.ForgetAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static void MapDiscovery(RouteGroupBuilder servers)
    {
        servers.MapPost("/{id:guid}/test", TestAsync).WithName("McpServers_Test")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        servers.MapGet("/{id:guid}/tools", ToolsAsync).WithName("McpServers_Tools").ProducesProblem(StatusCodes.Status404NotFound);
        MapOAuth(servers);
    }

    private static async Task<Ok<McpTestResult>> TestAsync(Guid id, McpTestRequest? request, McpDiscoveryService discovery, CancellationToken ct) =>
        TypedResults.Ok(await discovery.TestAsync(id, request?.AgentId, ct));

    private static async Task<Ok<IReadOnlyList<McpToolDto>>> ToolsAsync(Guid id, McpServerService service, CancellationToken ct) =>
        TypedResults.Ok(McpDiscoveryService.Map(await service.FindAsync(id, tracking: false, ct)));

    private static async Task<Ok<IReadOnlyList<McpServerDto>>> ListAsync(McpServerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(ct));

    private static async Task<Ok<McpServerDto>> GetAsync(Guid id, HttpResponse response, McpServerService service, CancellationToken ct)
    {
        var server = await service.FindAsync(id, tracking: false, ct);
        ETags.Set(response, server.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(server, ct));
    }

    private static async Task<Created<McpServerDto>> CreateAsync(
        McpServerRequest request, HttpResponse response, McpServerService service, McpDiscoveryService discovery, CancellationToken ct)
    {
        var server = await service.CreateAsync(request, ct);
        await discovery.DiscoverAfterSaveAsync(server, ct);
        ETags.Set(response, server.ConcurrencyStamp);
        return TypedResults.Created($"/api/mcp-servers/{server.Id}", await service.ToDtoAsync(server, ct));
    }

    private static async Task<Ok<McpServerDto>> UpdateAsync(
        Guid id, McpServerRequest request, HttpRequest http, HttpResponse response, McpServerService service, McpDiscoveryService discovery,
        IMcpClientPool pool, CancellationToken ct)
    {
        var server = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, server.ConcurrencyStamp);
        await service.UpdateAsync(server, request, ct);
        await pool.CloseServerAsync(server.Id);
        await discovery.DiscoverAfterSaveAsync(server, ct);
        ETags.Set(response, server.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(server, ct));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, McpServerService service, IMcpClientPool pool, CancellationToken ct)
    {
        await service.DeleteAsync(await service.FindAsync(id, tracking: true, ct), ct);
        await pool.CloseServerAsync(id);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<McpImportResult>> ImportAsync(McpImportRequest request, McpServerService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ImportAsync(request.Json, ct));
}
