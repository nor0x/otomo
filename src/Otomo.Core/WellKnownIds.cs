namespace Otomo.Core;

/// <summary>
/// Stable IDs of seeded rows. Seeding matches built-ins by these IDs and updates them in place (spec 02 §6).
/// Never change a value once released.
/// </summary>
public static class WellKnownIds
{
    /// <summary>The default workspace; in v1 the only one (D1).</summary>
    public static readonly Guid DefaultWorkspace = new("01900000-0000-7000-8000-000000000001");

    /// <summary>The built-in home pack <c>otomo/otomo</c> (spec 26 §6.2); served from the assembly, never stored.</summary>
    public static readonly Guid BuiltInHomePack = new("01900000-0000-7000-8000-000000000401");

    /// <summary>Built-in sandbox template <c>default</c> (spec 09).</summary>
    public static readonly Guid DefaultSandboxTemplate = new("01900000-0000-7000-8000-000000000101");

    /// <summary>Built-in skills (spec 12 §6) by name.</summary>
    public static IReadOnlyDictionary<string, Guid> BuiltInSkills { get; } = new Dictionary<string, Guid>(StringComparer.Ordinal)
    {
        ["docx"] = new("01900000-0000-7000-8000-000000000201"),
        ["xlsx"] = new("01900000-0000-7000-8000-000000000202"),
        ["pptx"] = new("01900000-0000-7000-8000-000000000203"),
        ["pdf"] = new("01900000-0000-7000-8000-000000000204"),
        ["vega-lite-chart"] = new("01900000-0000-7000-8000-000000000205"),
        ["web-app"] = new("01900000-0000-7000-8000-000000000206"),
        ["home-design"] = new("01900000-0000-7000-8000-000000000207"),
    };

    /// <summary>Built-in output types (spec 14 §4.1) by key.</summary>
    public static IReadOnlyDictionary<string, Guid> BuiltInOutputTypes { get; } = new Dictionary<string, Guid>(StringComparer.Ordinal)
    {
        ["markdown"] = new("01900000-0000-7000-8000-000000000301"),
        ["json"] = new("01900000-0000-7000-8000-000000000302"),
        ["chart"] = new("01900000-0000-7000-8000-000000000303"),
        ["html"] = new("01900000-0000-7000-8000-000000000304"),
        ["code"] = new("01900000-0000-7000-8000-000000000305"),
        ["pdf"] = new("01900000-0000-7000-8000-000000000306"),
        ["docx"] = new("01900000-0000-7000-8000-000000000307"),
        ["xlsx"] = new("01900000-0000-7000-8000-000000000308"),
        ["pptx"] = new("01900000-0000-7000-8000-000000000309"),
        ["openui"] = new("01900000-0000-7000-8000-000000000310"),
    };
}
