using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>
/// Table <c>home_packs</c>: a pack of home designs, themes and script blocks (spec 26 §4.2). <see cref="Key"/> is
/// <c>&lt;author&gt;/&lt;name&gt;</c> and unique per workspace. The built-in pack is not stored.
/// </summary>
public class HomePack : WorkspaceEntity, IConcurrencyStamped
{
    public string Key { get; set; } = "";
    public HomePackKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";

    /// <summary>The SemVer version of the manifest of the current version.</summary>
    public string Version { get; set; } = "";
    public int CurrentVersionNumber { get; set; }

    /// <summary>For installed packs: where it came from, so it can be updated.</summary>
    public HomePackSource? Source { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>home_pack_versions</c>: an immutable file set of a pack; every save adds one.</summary>
public class HomePackVersion : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PackId { get; set; }
    public int Number { get; set; }
    public JsonElement Manifest { get; set; }
    public HomePackFile[] Files { get; set; } = [];
    public string? ChangeNote { get; set; }

    /// <summary>The user who saved it; null when an agent or the system did.</summary>
    public Guid? CreatedByUserId { get; set; }

    /// <summary>The agent that saved it through the home tools (spec 26 §6.10).</summary>
    public Guid? CreatedByAgentId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
