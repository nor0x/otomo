using Otomo.Sandbox;
using Otomo.Server.Endpoints;

namespace Otomo.Server.Hosting;

/// <summary>
/// What this server offers (spec 03 <c>features</c>): <c>available</c>, <c>disabled</c> (turned off in config) or
/// <c>unavailable</c> (not possible here or not built yet). The agent editor hides sections whose feature is not
/// available (spec 05 AG-07). Each area's spec switches its flag to <c>available</c> when it lands.
/// </summary>
public static class ServerFeatures
{
    public const string Available = "available";
    public const string Disabled = "disabled";
    public const string Unavailable = "unavailable";

    /// <summary><paramref name="engine"/>: the container engine's last known state (spec 09 §6.1).</summary>
    public static FeaturesDto For(OtomoServerOptions options, EngineStatus engine)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(engine);
        var sandbox = string.Equals(options.Sandbox.Provider, "None", StringComparison.OrdinalIgnoreCase) ? Disabled
            : engine.IsAvailable ? Available
            : Unavailable;
        return new FeaturesDto(
            Sandbox: sandbox,
            // The browser reports "available" once spec 10 implements it.
            Browser: sandbox == Disabled ? Disabled : Unavailable,
            Knowledge: Unavailable,
            Skills: Unavailable,
            Mcp: Unavailable,
            OutputTypes: Unavailable,
            ExternalCli: Unavailable,
            Approvals: Unavailable,
            Delegation: Unavailable);
    }

    public static bool SandboxAvailable(OtomoServerOptions options, EngineStatus engine) => For(options, engine).Sandbox == Available;
}
