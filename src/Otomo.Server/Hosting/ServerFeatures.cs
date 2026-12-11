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

    public static FeaturesDto For(OtomoServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Sandbox and browser report "available" once spec 09 and 10 implement them.
        var sandbox = string.Equals(options.Sandbox.Provider, "None", StringComparison.OrdinalIgnoreCase) ? Disabled : Unavailable;
        return new FeaturesDto(
            Sandbox: sandbox,
            Browser: sandbox,
            Knowledge: Unavailable,
            Skills: Unavailable,
            Mcp: Unavailable,
            OutputTypes: Unavailable,
            ExternalCli: Unavailable,
            Approvals: Unavailable,
            Delegation: Unavailable);
    }

    public static bool SandboxAvailable(OtomoServerOptions options) => For(options).Sandbox == Available;
}
