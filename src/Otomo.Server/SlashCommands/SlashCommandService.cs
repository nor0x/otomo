using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;

namespace Otomo.Server.SlashCommands;

/// <summary>A user-defined slash command (spec 20 §6.3); <c>AgentId</c> null means every agent's chat.</summary>
public sealed record SlashCommandDto(
    Guid Id, string Name, string Description, string PromptTemplate, Guid? AgentId, bool Enabled, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record SlashCommandRequest(
    [property: Required, StringLength(32, MinimumLength = 1)] string Name,
    [property: StringLength(500)] string? Description,
    [property: Required, StringLength(SlashCommandService.MaxTemplateLength, MinimumLength = 1)] string PromptTemplate,
    Guid? AgentId,
    bool Enabled = true);

/// <summary>
/// User-defined slash commands (spec 20 §6.3, ST-06): a name <c>[a-z0-9-]{1,32}</c> that is unique in the workspace and
/// is not a built-in command (spec 19 §6.3), a description and a prompt template (<c>{{input}}</c>, <c>{{date}}</c>,
/// <c>{{agent.name}}</c>; the composer expands it). A command scoped to an agent shows only in that agent's chats.
/// Changes emit <c>slashCommands.updated</c>, so open composers refresh their menus.
/// </summary>
public sealed partial class SlashCommandService(OtomoDbContext db, IEventPublisher events)
{
    public const int MaxTemplateLength = 8000;
    public const int MaxCommands = 500;
    public const string UpdatedEvent = "slashCommands.updated";

    /// <summary>The composer's built-in commands (spec 19 §6.3); user commands cannot take these names.</summary>
    public static IReadOnlyList<string> BuiltinNames { get; } = ["new", "stop", "terminal", "files", "artifacts", "plan", "settings", "trace"];

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex NamePattern();

    /// <summary>The workspace's commands by name; with <paramref name="agentId"/>, only those that show in its chats.</summary>
    public async Task<IReadOnlyList<SlashCommandDto>> ListAsync(Guid? agentId, CancellationToken ct)
    {
        var query = db.SlashCommands.AsNoTracking();
        if (agentId is { } id)
        {
            query = query.Where(c => c.AgentId == null || c.AgentId == id);
        }
        var commands = await query.OrderBy(c => c.Name).Take(MaxCommands).ToListAsync(ct);
        return [.. commands.Select(ToDto)];
    }

    public async Task<SlashCommand> FindAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.SlashCommands : db.SlashCommands.AsNoTracking();
        return await query.FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw OtomoException.NotFound("slash_command_not_found", "The slash command does not exist.");
    }

    public async Task<SlashCommand> CreateAsync(SlashCommandRequest request, Guid? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await db.SlashCommands.CountAsync(ct) >= MaxCommands)
        {
            throw OtomoException.Conflict("too_many_slash_commands", $"A workspace has at most {MaxCommands} slash commands.");
        }
        var command = new SlashCommand { CreatedByUserId = userId };
        await ApplyAsync(command, request, ct);
        db.SlashCommands.Add(command);
        await SaveAsync(command, ct);
        return command;
    }

    public async Task UpdateAsync(SlashCommand command, SlashCommandRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(request);
        await ApplyAsync(command, request, ct);
        await SaveAsync(command, ct);
    }

    public async Task DeleteAsync(SlashCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        db.SlashCommands.Remove(command);
        await db.SaveChangesAsync(ct);
        await events.PublishAsync("workspace", UpdatedEvent, new { id = command.Id }, ct);
    }

    public static SlashCommandDto ToDto(SlashCommand c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id, c.Name, c.Description, c.PromptTemplate, c.AgentId, c.Enabled, c.CreatedAt, c.UpdatedAt);
    }

    private async Task ApplyAsync(SlashCommand command, SlashCommandRequest request, CancellationToken ct)
    {
        var name = request.Name.Trim().ToLowerInvariant();
        if (!NamePattern().IsMatch(name))
        {
            throw OtomoException.Validation("invalid_name", "A command name has 1 to 32 lowercase letters, digits and dashes.");
        }
        if (BuiltinNames.Contains(name, StringComparer.Ordinal))
        {
            throw OtomoException.Conflict("reserved_name", $"/{name} is a built-in command. Choose another name.");
        }
        if (await db.SlashCommands.AnyAsync(c => c.Name == name && c.Id != command.Id, ct))
        {
            throw OtomoException.Conflict("name_taken", $"There is already a /{name} command.");
        }
        if (string.IsNullOrWhiteSpace(request.PromptTemplate))
        {
            throw OtomoException.Validation("invalid_template", "The prompt template is empty.");
        }
        if (request.AgentId is { } agentId && !await db.Agents.AnyAsync(a => a.Id == agentId, ct))
        {
            throw new OtomoException("agent_not_found", "The agent of the command does not exist.");
        }
        command.Name = name;
        command.Description = request.Description?.Trim() ?? "";
        command.PromptTemplate = request.PromptTemplate;
        command.AgentId = request.AgentId;
        command.Enabled = request.Enabled;
    }

    private async Task SaveAsync(SlashCommand command, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // Two writers took the same name at once: the unique index refused the second.
            throw OtomoException.Conflict("name_taken", $"There is already a /{command.Name} command.");
        }
        await events.PublishAsync("workspace", UpdatedEvent, new { id = command.Id }, ct);
    }
}
