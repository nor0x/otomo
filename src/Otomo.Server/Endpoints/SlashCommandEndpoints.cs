using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.SlashCommands;

namespace Otomo.Server.Endpoints;

/// <summary>User-defined slash commands (spec 20 §5, ST-06).</summary>
internal static class SlashCommandEndpoints
{
    public static void MapSlashCommandEndpoints(this IEndpointRouteBuilder app)
    {
        var commands = app.MapGroup("/api/slash-commands").WithTags("Slash commands");
        commands.MapGet("", ListAsync).WithName("SlashCommands_List");
        commands.MapGet("/{id:guid}", GetAsync).WithName("SlashCommands_Get").ProducesProblem(StatusCodes.Status404NotFound);
        commands.MapPost("", CreateAsync).WithValidation().WithName("SlashCommands_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        commands.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("SlashCommands_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        commands.MapDelete("/{id:guid}", DeleteAsync).WithName("SlashCommands_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    /// <summary>All commands by name; <c>agentId</c> gives the ones that show in that agent's chats (its own and the global ones).</summary>
    private static async Task<Ok<IReadOnlyList<SlashCommandDto>>> ListAsync(Guid? agentId, SlashCommandService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(agentId, ct));

    private static async Task<Ok<SlashCommandDto>> GetAsync(Guid id, HttpResponse response, SlashCommandService service, CancellationToken ct)
    {
        var command = await service.FindAsync(id, tracking: false, ct);
        ETags.Set(response, command.ConcurrencyStamp);
        return TypedResults.Ok(SlashCommandService.ToDto(command));
    }

    private static async Task<Created<SlashCommandDto>> CreateAsync(
        SlashCommandRequest request, ClaimsPrincipal user, HttpResponse response, SlashCommandService service, CancellationToken ct)
    {
        var command = await service.CreateAsync(request, user.GetUserId(), ct);
        ETags.Set(response, command.ConcurrencyStamp);
        return TypedResults.Created($"/api/slash-commands/{command.Id}", SlashCommandService.ToDto(command));
    }

    private static async Task<Ok<SlashCommandDto>> UpdateAsync(
        Guid id, SlashCommandRequest request, HttpRequest http, HttpResponse response, SlashCommandService service, CancellationToken ct)
    {
        var command = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, command.ConcurrencyStamp);
        await service.UpdateAsync(command, request, ct);
        ETags.Set(response, command.ConcurrencyStamp);
        return TypedResults.Ok(SlashCommandService.ToDto(command));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, HttpRequest http, SlashCommandService service, CancellationToken ct)
    {
        var command = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, command.ConcurrencyStamp);
        await service.DeleteAsync(command, ct);
        return TypedResults.NoContent();
    }
}
