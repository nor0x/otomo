namespace Otomo.Core.CliAccounts;

/// <summary>Where a CLI account lives inside a container (spec 28 §4.4, D82).</summary>
public static class CliAccountPaths
{
    public const string Root = "/otomo/accounts";

    /// <summary>The helper in otomo's sandbox base image (spec 28 §5.3).</summary>
    public const string Helper = "otomo-cli-account";

    /// <summary><c>claude-code</c> or <c>codex</c>: the account's folder and the helper's CLI argument.</summary>
    public static string Slug(ExternalCliKind cli) => cli switch
    {
        ExternalCliKind.ClaudeCode => "claude-code",
        ExternalCliKind.Codex => "codex",
        _ => throw new ArgumentOutOfRangeException(nameof(cli)),
    };

    /// <summary>The mount point of the account volume.</summary>
    public static string Mount(ExternalCliKind cli) => $"{Root}/{Slug(cli)}";

    /// <summary>The account's own CLI install (npm prefix).</summary>
    public static string CliBin(ExternalCliKind cli) => $"{Mount(cli)}/cli/bin";

    /// <summary>Claude Code's long-lived token from <c>claude setup-token</c>.</summary>
    public static string ClaudeToken => $"{Mount(ExternalCliKind.ClaudeCode)}/oauth-token";

    /// <summary>The account's <c>CODEX_HOME</c>.</summary>
    public static string CodexHome => $"{Mount(ExternalCliKind.Codex)}/home";

    public static string CodexAuth => $"{CodexHome}/auth.json";

    /// <summary>Claude Code's mount is read-only in agent sandboxes; Codex writes refreshed tokens (D82).</summary>
    public static bool ReadOnlyInAgents(ExternalCliKind cli) => cli == ExternalCliKind.ClaudeCode;
}
