using Microsoft.Extensions.Configuration;

namespace Otomo.Server.Hosting;

/// <summary>Maps the <c>otomo-server</c> flags to configuration keys (spec 03 §5.1).</summary>
internal static class CommandLine
{
    public static readonly Dictionary<string, string> SwitchMappings = new(StringComparer.Ordinal)
    {
        ["--data-dir"] = "Otomo:DataDir",
        ["--urls"] = "Otomo:Urls",
        ["--mode"] = "Otomo:Mode",
        ["--embedded-token-file"] = "Otomo:Auth:EmbeddedTokenFile",
        ["--parent-pid"] = "Otomo:ParentPid",
        ["--spa-root"] = "Otomo:SpaRoot",
        ["--public-base-url"] = "Otomo:PublicBaseUrl",
    };

    public static void Apply(IConfigurationManager configuration, string[] args, OtomoHostOptions? host)
    {
        configuration.AddCommandLine(args, SwitchMappings);

        var overrides = new Dictionary<string, string?>();
        if (host is not null)
        {
            if (host.DataDir is not null) overrides["Otomo:DataDir"] = host.DataDir;
            if (host.Urls is not null) overrides["Otomo:Urls"] = host.Urls;
            if (host.SpaRoot is not null) overrides["Otomo:SpaRoot"] = host.SpaRoot;
            if (host.EmbeddedToken is not null) overrides["Otomo:Auth:EmbeddedToken"] = host.EmbeddedToken;
            overrides["Otomo:Mode"] = host.Mode.ToString();
        }

        // The token is passed in a file so it does not show up in process listings.
        var tokenFile = configuration["Otomo:Auth:EmbeddedTokenFile"];
        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            overrides["Otomo:Auth:EmbeddedToken"] = File.ReadAllText(tokenFile).Trim();
        }
        if (overrides.Count > 0)
        {
            configuration.AddInMemoryCollection(overrides);
        }
    }
}
