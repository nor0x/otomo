using System.Text;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Fake;

/// <summary>
/// Claude Code and the Codex CLI in the fake sandbox, for end-to-end tests of external CLI agents (spec 08 EH-10). Like
/// <c>tests/fixtures/fake-cli/fake-claude.sh</c> and <c>fake-codex.sh</c>, it never contacts a vendor and holds no
/// credentials: the install command "installs" a marker, the version check answers when it exists, the sign-in terminal
/// writes a placeholder credential file, and a run's process ends at once with a transcript as its output
/// (<c>claude.jsonl</c> / <c>codex.jsonl</c> from the transcripts folder, or a short built-in one). Lines starting
/// with <c>#</c> (the scripts' directives) are left out. Testing only.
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

    /// <summary>Teaches <paramref name="session"/> the fake CLIs; <paramref name="transcripts"/> is a folder of transcripts or null.</summary>
    public static void Attach(FakeSandboxSession session, string? transcripts)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.OnExec(request =>
        {
            foreach (var cli in Clis)
            {
                if (request.Command.Contains($"command -v {cli.Binary}", StringComparison.Ordinal))
                {
                    return session.Exists(Marker(cli))
                        ? new ExecResult(0, cli.Version + "\n", "", 5, false, false)
                        : new ExecResult(127, "", "", 5, false, false);
                }
            }
            return null;
        });
        session.OnProcess(spec =>
        {
            var command = spec.Shell ? spec.Command : string.Join(' ', new[] { spec.Command }.Concat(spec.Args ?? []));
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
            foreach (var cli in Clis)
            {
                if (command?.Contains(cli.LoginFragment, StringComparison.Ordinal) == true)
                {
                    session.AddFile(cli.Credentials, "{\"fake\":true}\n", "0600");
                }
            }
        };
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
