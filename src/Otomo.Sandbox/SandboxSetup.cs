using System.Security.Cryptography;
using System.Text;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Docker;

namespace Otomo.Sandbox;

/// <summary>
/// First-time setup per template revision and the startup script (spec 09 §6.3 steps 6–7). Setup runs once per revision:
/// repos are cloned, the setup script runs as <c>agent</c>, and <c>~/.otomo/setup-&lt;revision&gt;.done</c> marks success.
/// Setup scripts must be idempotent: they rerun when the revision changes.
/// </summary>
public static class SandboxSetup
{
    public const int ScriptTimeoutSeconds = SandboxdApi.MaxExecTimeoutSeconds;
    private const int LogTailLines = 20;

    public static string MarkerPath(string revision) => $"~/.otomo/setup-{revision}.done";

    /// <summary>
    /// Runs setup if this revision has not been set up yet and returns true when it ran. <c>repoSecrets</c> are the decrypted repo
    /// credentials by secret ID; they reach git only through the environment of the clone command.
    /// </summary>
    public static async Task<bool> EnsureSetupAsync(ISandboxSession session, SandboxTemplate template, IReadOnlyDictionary<Guid, string> repoSecrets,
        IProgress<string> log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(repoSecrets);
        ArgumentNullException.ThrowIfNull(log);
        var marker = MarkerPath(template.Revision);
        if (await ExistsAsync(session, marker, ct))
        {
            return false;
        }
        // Output is redacted against every repo credential: git or a setup script could echo one.
        var redact = new Redactor(repoSecrets.Values);
        foreach (var repo in template.Repos)
        {
            await CloneAsync(session, repo, repo.SecretId is { } id ? repoSecrets.GetValueOrDefault(id) : null, redact, log, ct);
        }
        if (!string.IsNullOrWhiteSpace(template.SetupScript))
        {
            log.Report("Running the setup script");
            var result = await RunScriptAsync(session, $"setup-{template.Revision}", template.SetupScript, ct);
            Report(log, result, redact);
            if (result.ExitCode != 0)
            {
                throw new SandboxProvisioningException(SandboxProvisioningException.SetupFailed,
                    (result.TimedOut ? "The setup script timed out." : $"The setup script failed with exit code {result.ExitCode}.") + Tail(result, redact));
            }
        }
        using var done = new MemoryStream(Encoding.UTF8.GetBytes(template.Revision + "\n"));
        await session.WriteFileAsync(marker, done, null, ct);
        return true;
    }

    /// <summary>Runs the startup script (every start). Its failure is logged, not fatal: the sandbox stays usable.</summary>
    public static async Task<ExecResult?> RunStartupAsync(ISandboxSession session, SandboxTemplate template, IProgress<string> log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(template.StartupScript))
        {
            return null;
        }
        log.Report("Running the startup script");
        var result = await RunScriptAsync(session, "startup", template.StartupScript, ct);
        Report(log, result, Redactor.None);
        if (result.ExitCode != 0)
        {
            log.Report($"The startup script failed with exit code {result.ExitCode}.");
        }
        return result;
    }

    private static async Task CloneAsync(ISandboxSession session, TemplateRepo repo, string? secret, Redactor redact, IProgress<string> log, CancellationToken ct)
    {
        var path = string.IsNullOrWhiteSpace(repo.Path) ? RepoName(repo.Url) : repo.Path.Trim();
        if (await ExistsAsync(session, path.TrimEnd('/') + "/.git", ct))
        {
            log.Report($"{repo.Url} is already cloned at {path}");
            return;
        }
        log.Report($"Cloning {repo.Url} into {path}");
        var env = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };
        var askPass = "";
        if (secret is not null)
        {
            // A one-shot GIT_ASKPASS helper: it reads the credential from the environment of this one command and is deleted after.
            askPass = $"~/.otomo/askpass-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
            using var script = new MemoryStream(Encoding.UTF8.GetBytes(
                "#!/bin/sh\ncase \"$1\" in\n  Username*) echo \"${OTOMO_GIT_USERNAME:-x-access-token}\" ;;\n  *) echo \"$OTOMO_GIT_TOKEN\" ;;\nesac\n"));
            await session.WriteFileAsync(askPass, script, "0700", ct);
            env["GIT_ASKPASS"] = askPass.Replace("~", SandboxdApi.HomePath, StringComparison.Ordinal);
            env["OTOMO_GIT_TOKEN"] = secret;
        }
        try
        {
            var branch = string.IsNullOrWhiteSpace(repo.Branch) ? "" : $"--branch {Quote(repo.Branch)} ";
            var result = await session.ExecAsync(new ExecRequest
            {
                Command = $"mkdir -p \"$(dirname {Quote(path)})\" && git clone {branch}-- {Quote(repo.Url)} {Quote(path)}",
                Env = env,
                TimeoutSeconds = ScriptTimeoutSeconds,
            }, ct);
            Report(log, result, redact);
            if (result.ExitCode != 0)
            {
                throw new SandboxProvisioningException(SandboxProvisioningException.SetupFailed,
                    $"Cloning {repo.Url} failed with exit code {result.ExitCode}." + Tail(result, redact));
            }
        }
        finally
        {
            if (askPass.Length > 0)
            {
                try
                {
                    await session.DeleteFileAsync(askPass, false, CancellationToken.None);
                }
                catch (OtomoException)
                {
                    // Best effort; the helper holds no secret itself.
                }
            }
        }
    }

    private static async Task<ExecResult> RunScriptAsync(ISandboxSession session, string name, string script, CancellationToken ct)
    {
        var path = $"~/.otomo/{name}.sh";
        using (var content = new MemoryStream(Encoding.UTF8.GetBytes(script.Replace("\r\n", "\n", StringComparison.Ordinal))))
        {
            await session.WriteFileAsync(path, content, "0700", ct);
        }
        return await session.ExecAsync(new ExecRequest { Command = $"bash {path}", TimeoutSeconds = ScriptTimeoutSeconds }, ct);
    }

    private static async Task<bool> ExistsAsync(ISandboxSession session, string path, CancellationToken ct)
    {
        try
        {
            await session.StatAsync(path, ct);
            return true;
        }
        catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
        {
            return false;
        }
    }

    private static void Report(IProgress<string> log, ExecResult result, Redactor redact)
    {
        foreach (var line in (result.Stdout + result.Stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            log.Report(redact.Apply(line.TrimEnd('\r')));
        }
    }

    private static string Tail(ExecResult result, Redactor redact)
    {
        var lines = (result.Stdout + result.Stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? "" : "\n" + redact.Apply(string.Join('\n', lines.TakeLast(LogTailLines)));
    }

    private sealed class Redactor(IEnumerable<string> secrets)
    {
        public static readonly Redactor None = new([]);

        private readonly string[] _secrets = [.. secrets.Where(s => s.Length >= 4).OrderByDescending(s => s.Length)];

        public string Apply(string text)
        {
            foreach (var secret in _secrets)
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }
            return text;
        }
    }

    /// <summary>Single-quotes a value for bash.</summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static string RepoName(string url)
    {
        var name = url.TrimEnd('/').Split('/', ':')[^1];
        return name.EndsWith(".git", StringComparison.Ordinal) ? name[..^4] : name;
    }
}
