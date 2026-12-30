using System.Text;
using System.Text.Json;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Fake;

/// <summary>
/// Claude Code and the Codex CLI in the fake sandbox, for end-to-end tests of external CLI agents (spec 08 EH-10). Like
/// <c>tests/fixtures/fake-cli/fake-claude.sh</c> and <c>fake-codex.sh</c>, it never contacts a vendor and holds no
/// credentials: the install command "installs" a marker, the version check answers when it exists, the sign-in terminal
/// writes a placeholder credential file, and a run's process ends at once with a transcript as its output
/// (<c>claude.jsonl</c> / <c>codex.jsonl</c> from the transcripts folder, or a short built-in one). Lines starting
/// with <c>#</c> (the scripts' directives) are left out. It also answers the CLI account helper
/// (<c>otomo-cli-account</c>, spec 28 §5.3) with placeholder files in the account folder: install, login (also through
/// the sign-in terminal), status, limits and logout, and side-by-side installs with <c>activate</c> (spec 28 §6.12): the
/// active and the previous version are kept in placeholder files. Testing only.
/// </summary>
public static class FakeCliEmulator
{
    private sealed record Cli(string Binary, string Package, string Version, string Credentials, string LoginFragment, string Transcript, string BuiltIn);

    private static readonly Cli[] Clis =
    [
        new("claude", "@anthropic-ai/claude-code", "2.1.346 (Claude Code)", $"{SandboxdApi.HomePath}/.claude/.credentials.json", "claude auth login", "claude.jsonl",
            """
            {"type":"system","subtype":"init","cwd":"/home/agent/workspace","session_id":"fake-claude-session","tools":["Bash","Read"],"model":"claude-fake"}
            {"type":"assistant","message":{"id":"msg_fake_1","type":"message","role":"assistant","model":"claude-fake","content":[{"type":"text","text":"Hello from the fake Claude Code. No model was called."}]},"session_id":"fake-claude-session"}
            {"type":"result","subtype":"success","is_error":false,"num_turns":1,"result":"Hello from the fake Claude Code.","session_id":"fake-claude-session","total_cost_usd":0,"usage":{"input_tokens":10,"output_tokens":12}}
            """),
        new("codex", "@openai/codex", "codex-cli 0.177.4", $"{SandboxdApi.HomePath}/.codex/auth.json", "codex login", "codex.jsonl",
            """
            {"type":"thread.started","thread_id":"fake-codex-thread"}
            {"type":"turn.started"}
            {"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"Hello from the fake Codex. No model was called."}}
            {"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":12}}
            """),
    ];

    private static string Marker(Cli cli) => $"{SandboxdApi.HomePath}/.local/bin/{cli.Binary}";

    private static readonly (string Slug, string Binary, string Version, string Format)[] AccountClis =
        [("claude-code", "claude", "2.1.346", "{0} (Claude Code)"), ("codex", "codex", "0.177.4", "codex-cli {0}")];

    private static string ActiveFile(string slug) => $"/otomo/accounts/{slug}/cli/.fake-current";

    private static string PreviousFile(string slug) => $"/otomo/accounts/{slug}/cli/.fake-previous";

    private static string? ReadVersion(FakeSandboxSession session, string path) => session.FileExists(path) ? session.ReadText(path).Trim() : null;

    /// <summary>Switches the active version like the helper: the replaced one becomes the previous one.</summary>
    private static (string Active, string? Previous) Activate(FakeSandboxSession session, string slug, string defaultVersion, string version)
    {
        var active = ReadVersion(session, ActiveFile(slug)) ?? defaultVersion;
        var previous = ReadVersion(session, PreviousFile(slug));
        if (active != version)
        {
            previous = active;
        }
        session.AddFile(ActiveFile(slug), version + "\n");
        if (previous is null || previous == version)
        {
            session.RemoveFile(PreviousFile(slug));
            previous = null;
        }
        else
        {
            session.AddFile(PreviousFile(slug), previous + "\n");
        }
        return (version, previous);
    }

    private static string AccountMarker(string slug, string binary) => $"/otomo/accounts/{slug}/cli/bin/{binary}";

    private static string AccountCredential(string slug) =>
        slug == "codex" ? "/otomo/accounts/codex/home/auth.json" : "/otomo/accounts/claude-code/oauth-token";

    /// <summary>The fake Claude Code <c>/usage</c> text the helper prints for <c>limits</c>.</summary>
    public const string FakeUsage = "Current session: 21% used · resets 11:40pm (UTC)\nCurrent week (all models): 4% used · resets Dec 25, 9am (UTC)";

    private static ExecResult Answer(string json, int exitCode = 0) => new(exitCode, json + "\n", "", 5, false, false);

    /// <summary>The account helper's answer to <paramref name="command"/>, or null when it is not a helper call.</summary>
    private static ExecResult? Helper(FakeSandboxSession session, string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.IndexOf(parts, "otomo-cli-account");
        if (at < 0 || parts.Length < at + 3)
        {
            return null;
        }
        var (verb, slug) = (parts[at + 1], parts[at + 2]);
        var arg = parts.Length > at + 3 && parts[at + 3] != "2>&1" ? parts[at + 3].Trim('\'') : null;
        var cli = AccountClis.FirstOrDefault(c => c.Slug == slug);
        if (cli.Binary is null)
        {
            return Answer("""{"error":{"code":"invalid_cli","message":"Unknown CLI."}}""", 1);
        }
        var installed = session.Exists(AccountMarker(slug, cli.Binary));
        var signedIn = session.Exists(AccountCredential(slug));
        switch (verb)
        {
            case "install":
                {
                    // A version that names "broken" fails the smoke test and leaves the active version as it is.
                    if (arg?.Contains("broken", StringComparison.Ordinal) == true)
                    {
                        return Answer(JsonSerializer.Serialize(new { error = new { code = "smoke_test_failed", message = cli.Binary + " --help no longer lists --json. The current version stays active." } }), 1);
                    }
                    var first = !installed;
                    session.AddFile(AccountMarker(slug, cli.Binary), "#!/bin/sh\n# fake\n", "0755");
                    var (active, previous) = first ? Activate(session, slug, arg ?? cli.Version, arg ?? cli.Version) : Activate(session, slug, cli.Version, arg ?? cli.Version);
                    return Answer(JsonSerializer.Serialize(new { cliVersion = string.Format(System.Globalization.CultureInfo.InvariantCulture, cli.Format, active), activeVersion = active, previousVersion = previous }));
                }
            case "activate":
                {
                    var previous = ReadVersion(session, PreviousFile(slug));
                    var current = ReadVersion(session, ActiveFile(slug)) ?? cli.Version;
                    if (!installed || arg is null || (arg != previous && arg != current))
                    {
                        return Answer(JsonSerializer.Serialize(new { error = new { code = "version_not_installed", message = $"Version {arg} is not installed in this account." } }), 1);
                    }
                    var (active, now) = Activate(session, slug, cli.Version, arg);
                    return Answer(JsonSerializer.Serialize(new { cliVersion = string.Format(System.Globalization.CultureInfo.InvariantCulture, cli.Format, active), activeVersion = active, previousVersion = now }));
                }
            case "status":
                var version = ReadVersion(session, ActiveFile(slug)) ?? cli.Version;
                return Answer(JsonSerializer.Serialize(new
                {
                    installed,
                    cliVersion = installed ? string.Format(System.Globalization.CultureInfo.InvariantCulture, cli.Format, version) : null,
                    activeVersion = installed ? version : null,
                    previousVersion = installed ? ReadVersion(session, PreviousFile(slug)) : null,
                    signedIn,
                    expired = false,
                    plan = signedIn && slug == "codex" ? "plus" : null,
                }));
            case "login":
                // Like the helper: the first sign-in installs the CLI.
                session.AddFile(AccountMarker(slug, cli.Binary), "#!/bin/sh\n# fake\n", "0755");
                session.AddFile(AccountCredential(slug), "fake\n", "0600");
                return Answer("""{"signedIn":true}""");
            case "limits" when !installed:
                return Answer("""{"error":{"code":"not_installed","message":"The CLI is not installed in this account yet."}}""", 1);
            case "limits" when !signedIn:
                return Answer("""{"error":{"code":"not_signed_in","message":"The account is not signed in."}}""", 1);
            case "limits" when slug == "codex":
                return Answer("""{"cli":"codex","observedAt":"2026-12-20T21:00:00Z","plan":"plus","rateLimits":{"primary":{"usedPercent":12,"windowDurationMins":300,"resetsAt":1893456000},"secondary":{"usedPercent":40,"windowDurationMins":10080,"resetsAt":1893801600}}}""");
            case "limits":
                return Answer(JsonSerializer.Serialize(new { cli = slug, observedAt = "2026-12-20T21:00:00Z", usage = FakeUsage }));
            case "logout":
                session.RemoveFile(AccountCredential(slug));
                return Answer("""{"signedIn":false}""");
            default:
                return null;
        }
    }

    /// <summary>Teaches <paramref name="session"/> the fake CLIs; <paramref name="transcripts"/> is a folder of transcripts or null.</summary>
    public static void Attach(FakeSandboxSession session, string? transcripts)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.OnExec(request =>
        {
            if (Helper(session, request.Command) is { } answer)
            {
                return answer;
            }
            foreach (var cli in Clis)
            {
                if (request.Command.Contains($"command -v {cli.Binary}", StringComparison.Ordinal))
                {
                    // The agent's own install, or a mounted account's when the command puts it on PATH (spec 28 §6.5).
                    var account = AccountClis.First(a => a.Binary == cli.Binary);
                    var onPath = request.Command.Contains($"/otomo/accounts/{account.Slug}/cli/bin", StringComparison.Ordinal);
                    var path = request.Command.Contains("otomo-cli-path:", StringComparison.Ordinal);
                    if (session.Exists(Marker(cli)))
                    {
                        // The agent's own install; a side-by-side one names its version in the marker.
                        var own = session.ReadText(Marker(cli)) is var text && text.Contains("# fake ", StringComparison.Ordinal)
                            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, account.Format, text[(text.IndexOf("# fake ", StringComparison.Ordinal) + 7)..].Trim())
                            : cli.Version;
                        return new ExecResult(0, (path ? $"otomo-cli-path:{Marker(cli)}\n" : "") + own + "\n", "", 5, false, false);
                    }
                    if (onPath && session.Exists(AccountMarker(account.Slug, cli.Binary)))
                    {
                        var active = ReadVersion(session, ActiveFile(account.Slug)) ?? account.Version;
                        return new ExecResult(0, (path ? $"otomo-cli-path:{AccountMarker(account.Slug, cli.Binary)}\n" : "")
                            + string.Format(System.Globalization.CultureInfo.InvariantCulture, account.Format, active) + "\n", "", 5, false, false);
                    }
                    return new ExecResult(127, "", "", 5, false, false);
                }
            }
            return null;
        });
        session.OnProcess(spec =>
        {
            var command = spec.Shell ? spec.Command : string.Join(' ', new[] { spec.Command }.Concat(spec.Args ?? []));
            if (command.Contains("OTOMO_CLI_ACCOUNTS_ROOT=", StringComparison.Ordinal) && AgentInstall(session, command) is { } own)
            {
                return own;
            }
            if (command.Contains("otomo-cli-account install ", StringComparison.Ordinal) && Helper(session, command) is { } installed)
            {
                return installed with { Stdout = "added 1 package (fake)\n" + installed.Stdout };
            }
            foreach (var cli in Clis)
            {
                if (command.Contains("npm install", StringComparison.Ordinal) && command.Contains(cli.Package, StringComparison.Ordinal))
                {
                    session.AddFile(Marker(cli), "#!/bin/sh\n# fake\n", "0755");
                    return new ExecResult(0, $"added 1 package ({cli.Package}, fake)\n", "", 5, false, false);
                }
                if (spec.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true
                    && command.Contains($"exec {cli.Binary} ", StringComparison.Ordinal))
                {
                    return new ExecResult(0, Transcript(cli, transcripts), "", 5, false, false);
                }
            }
            return null;
        });
        session.OnTerminal = (_, command) =>
        {
            if (command?.Contains("otomo-cli-account login ", StringComparison.Ordinal) == true)
            {
                Helper(session, command);
            }
            foreach (var cli in Clis)
            {
                if (command?.Contains(cli.LoginFragment, StringComparison.Ordinal) == true)
                {
                    session.AddFile(cli.Credentials, "{\"fake\":true}\n", "0600");
                }
            }
        };
    }

    /// <summary>
    /// The agent's side-by-side install through the helper (spec 28 §6.14): the marker names the version; a version that
    /// names "broken" fails the smoke test and leaves the installed one as it is.
    /// </summary>
    private static ExecResult? AgentInstall(FakeSandboxSession session, string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.IndexOf(parts, "install");
        if (at < 1 || parts.Length < at + 3 || parts[at - 1] != "otomo-cli-account")
        {
            return null;
        }
        var account = AccountClis.FirstOrDefault(c => c.Slug == parts[at + 1]);
        if (account.Binary is null)
        {
            return null;
        }
        var version = parts[at + 2].Trim('\'');
        if (version.Contains("broken", StringComparison.Ordinal))
        {
            return new ExecResult(1, JsonSerializer.Serialize(new { error = new { code = "smoke_test_failed", message = account.Binary + " --help no longer lists --json. The current version stays active." } }) + "\n", "", 5, false, false);
        }
        var cli = Clis.First(c => c.Binary == account.Binary);
        var exact = version == "latest" ? account.Version : version;
        session.AddFile(Marker(cli), $"#!/bin/sh\n# fake {exact}\n", "0755");
        return new ExecResult(0, $"added 1 package ({cli.Package}@{exact}, fake)\n" + JsonSerializer.Serialize(new { cliVersion = string.Format(System.Globalization.CultureInfo.InvariantCulture, account.Format, exact), activeVersion = exact }) + "\n", "", 5, false, false);
    }

    private static string Transcript(Cli cli, string? folder)
    {
        var file = folder is null ? null : Path.Combine(folder, cli.Transcript);
        var text = file is not null && File.Exists(file) ? File.ReadAllText(file) : cli.BuiltIn;
        var output = new StringBuilder();
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0 && !line.StartsWith('#'))
            {
                output.Append(line).Append('\n');
            }
        }
        return output.ToString();
    }
}
