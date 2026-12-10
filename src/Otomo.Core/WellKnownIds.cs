namespace Otomo.Core;

/// <summary>
/// Stable IDs of seeded rows. Seeding matches built-ins by these IDs and updates them in place (spec 02 §6).
/// Never change a value once released.
/// </summary>
public static class WellKnownIds
{
    /// <summary>The default workspace; in v1 the only one (D1).</summary>
    public static readonly Guid DefaultWorkspace = new("01900000-0000-7000-8000-000000000001");

    /// <summary>Built-in sandbox template <c>default</c> (spec 09).</summary>
    public static readonly Guid DefaultSandboxTemplate = new("01900000-0000-7000-8000-000000000101");
}
