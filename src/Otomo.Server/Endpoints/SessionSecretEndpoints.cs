using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Runtime.SessionSecrets;
using Otomo.Server.Runtime;

namespace Otomo.Server.Endpoints;

/// <summary>A session secret of a conversation without its value (spec 30 §4).</summary>
public sealed record SessionSecretDto(
    string Name,
    Guid ThreadId,
    Guid AgentId,
    Guid ProvidedByUserId,
    DateTimeOffset ProvidedAt,
    DateTimeOffset ExpiresAt,
    string[] AllowedHosts);

/// <summary>The session secrets of a thread: the list and "Forget" (spec 30 §5.2). Signed-in users only (D16).</summary>
internal static class SessionSecretEndpoints
{
    public static void MapSessionSecretEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/threads/{threadId:guid}/session-secrets").WithTags("SessionSecrets");
        group.MapGet("/", ListAsync).WithName("SessionSecrets_List")
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/{agentId:guid}/{name}", ForgetAsync).WithName("SessionSecrets_Forget")
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Ok<SessionSecretDto[]>> ListAsync(
        Guid threadId, ClaimsPrincipal user, ThreadService threads, ISessionSecretStore secrets, CancellationToken ct)
    {
        InputRequestEndpoints.RequireUser(user);
        await threads.RequireThreadAsync(threadId, ct);
        return TypedResults.Ok(secrets.List(threadId).Select(ToDto).ToArray());
    }

    private static async Task<NoContent> ForgetAsync(
        Guid threadId, Guid agentId, string name, ClaimsPrincipal user, ThreadService threads, ISessionSecretStore secrets, CancellationToken ct)
    {
        InputRequestEndpoints.RequireUser(user);
        await threads.RequireThreadAsync(threadId, ct);
        if (!secrets.Remove(threadId, agentId, name))
        {
            throw OtomoException.NotFound("session_secret_not_found", "The conversation has no such session secret.");
        }
        return TypedResults.NoContent();
    }

    private static SessionSecretDto ToDto(SessionSecretInfo info) =>
        new(info.Name, info.ThreadId, info.AgentId, info.ProvidedByUserId, info.ProvidedAt, info.ExpiresAt, info.AllowedHosts);
}
