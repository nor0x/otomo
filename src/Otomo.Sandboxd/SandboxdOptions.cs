using System.Globalization;
using System.Net;

namespace Otomo.Sandboxd;

/// <summary>
/// Startup options. Each comes from a command-line flag, else an environment variable, else the in-container default:
/// <c>--listen</c> / <c>OTOMO_SANDBOXD_LISTEN</c> (<c>0.0.0.0:7000</c>), <c>--bridge-listen</c> /
/// <c>OTOMO_SANDBOXD_BRIDGE_LISTEN</c> (<c>127.0.0.1:7001</c>, <c>none</c> turns the bridge listener off),
/// <c>--token-file</c> / <c>OTOMO_SANDBOXD_TOKEN_FILE</c> (<c>/run/otomo/token</c>), <c>--home</c> /
/// <c>OTOMO_SANDBOXD_HOME</c> (<c>$HOME</c>, else <c>/home/agent</c>) and <c>--capabilities</c> /
/// <c>OTOMO_CAPABILITIES</c> (comma separated, default <c>shell</c>).
/// </summary>
public sealed class SandboxdOptions
{
    public required IPEndPoint Listen { get; init; }
    public IPEndPoint? BridgeListen { get; init; }
    public required string TokenFile { get; init; }
    public required string Home { get; init; }
    public required string[] Capabilities { get; init; }

    public string Workspace => Path.Combine(Home, "workspace");
    public string StateDir => Path.Combine(Home, ".otomo");
    public string ProcessDir => Path.Combine(StateDir, "proc");
    public string TerminalDir => Path.Combine(StateDir, "pty");

    public static SandboxdOptions Parse(string[] args)
    {
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{arg}'.");
            }
            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                flags[arg[2..eq]] = arg[(eq + 1)..];
            }
            else if (i + 1 < args.Length)
            {
                flags[arg[2..]] = args[++i];
            }
            else
            {
                throw new ArgumentException($"Missing value for '{arg}'.");
            }
        }

        string? Get(string flag, string env) =>
            flags.TryGetValue(flag, out var value) ? value : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e : null;

        var home = Get("home", "OTOMO_SANDBOXD_HOME") ?? Environment.GetEnvironmentVariable("HOME") ?? "/home/agent";
        var bridge = Get("bridge-listen", "OTOMO_SANDBOXD_BRIDGE_LISTEN") ?? "127.0.0.1:7001";
        return new SandboxdOptions
        {
            Listen = ParseEndPoint(Get("listen", "OTOMO_SANDBOXD_LISTEN") ?? "0.0.0.0:7000"),
            BridgeListen = string.Equals(bridge, "none", StringComparison.OrdinalIgnoreCase) ? null : ParseEndPoint(bridge),
            TokenFile = Get("token-file", "OTOMO_SANDBOXD_TOKEN_FILE") ?? "/run/otomo/token",
            Home = Path.GetFullPath(home),
            Capabilities = (Get("capabilities", "OTOMO_CAPABILITIES") ?? "shell")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        };
    }

    private static IPEndPoint ParseEndPoint(string value)
    {
        var colon = value.LastIndexOf(':');
        if (colon <= 0 || !IPAddress.TryParse(value[..colon].Trim('[', ']'), out var address)
            || !int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            throw new ArgumentException($"'{value}' is not an address:port.");
        }
        return new IPEndPoint(address, port);
    }
}
