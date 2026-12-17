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

    /// <summary>
    /// <paramref name="engine"/>: the container engine's last known state (spec 09 §6.1). <paramref name="extraction"/>:
    /// document extraction (xberg) loads on this platform, which knowledge needs (spec 11 KN-02). <paramref name="mentions"/>:
    /// the mention task is registered (spec 23); without it the flag is absent, as on older servers, and clients do not send
    /// <c>parseMentions</c>.
    /// </summary>
    public static FeaturesDto For(OtomoServerOptions options, EngineStatus engine, bool extraction, bool mentions = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(engine);
        var sandbox = string.Equals(options.Sandbox.Provider, "None", StringComparison.OrdinalIgnoreCase) ? Disabled
            : engine.IsAvailable ? Available
            : Unavailable;
        return new FeaturesDto(
            Sandbox: sandbox,
            // The browser runs in the sandbox (spec 10); whether an agent's image has one shows when its sandbox runs.
            Browser: sandbox,
            Knowledge: extraction ? Available : Unavailable,
            Skills: Available,
            Mcp: Available,
            OutputTypes: Available,
            // External CLI agents run their CLI in the agent's sandbox (spec 08).
            ExternalCli: sandbox,
            Approvals: Available,
            Delegation: Available,
            Mentions: mentions ? Available : null);
    }

    public static bool SandboxAvailable(OtomoServerOptions options, EngineStatus engine) => For(options, engine, extraction: false).Sandbox == Available;
}
