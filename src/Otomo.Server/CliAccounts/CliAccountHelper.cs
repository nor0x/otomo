using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.CliAccounts;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.CliAccounts;

/// <summary>
/// The account sandbox of a CLI account (spec 28 §6.6) and the account helper in it (§5.3). The helper is the only code
/// that touches the account's credential; otomo reads only its last JSON line, which never holds one (D4, D80).
/// </summary>
public sealed class CliAccountHelper(SandboxManager manager)
{
    /// <summary>Largest helper answer otomo reads; its output is untrusted (D16).</summary>
    public const int MaxAnswerLength = 64 * 1024;

    /// <summary>The account's sandbox row, created when missing (it holds the account volume).</summary>
    public static async Task<Otomo.Core.Entities.Sandbox> EnsureSandboxAsync(OtomoDbContext db, CliAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(account);
        if (account.SandboxId is { } id && await db.Sandboxes.FirstOrDefaultAsync(s => s.Id == id, ct) is { } existing)
        {
            return existing;
        }
        var sandbox = new Otomo.Core.Entities.Sandbox
        {
            Purpose = SandboxPurpose.CliAccount,
            CliAccountId = account.Id,
            VolumeName = account.VolumeName,
            TemplateId = Guid.Empty,
            Resources = new SandboxResources { CpuLimit = 1, MemoryMb = 1024, PidsLimit = 256 },
        };
        db.Sandboxes.Add(sandbox);
        account.SandboxId = sandbox.Id;
        await db.SaveChangesAsync(ct);
        return sandbox;
    }

    /// <summary>Starts the account sandbox when needed and returns a session for it.</summary>
    public Task<ISandboxSession> SessionAsync(Guid sandboxId, CancellationToken ct) => manager.EnsureRunningAsync(sandboxId, recreate: false, ct);

    /// <summary>
    /// Runs <c>otomo-cli-account &lt;command&gt; &lt;cli&gt; [arg]</c> in the account sandbox and returns its last JSON line.
    /// A helper error (<c>{ error: { code, message } }</c>) becomes an <see cref="OtomoException"/> with that code.
    /// </summary>
    public async Task<JsonElement> RunAsync(Guid sandboxId, ExternalCliKind cli, string command, string? arg, TimeSpan timeout, CancellationToken ct)
    {
        var session = await SessionAsync(sandboxId, ct);
        var line = $"{CliAccountPaths.Helper} {command} {CliAccountPaths.Slug(cli)}" + (arg is null ? "" : " " + Quote(arg));
        var result = await session.ExecAsync(new ExecRequest { Command = line, TimeoutSeconds = (int)timeout.TotalSeconds }, ct);
        var answer = LastJson(result.Stdout);
        if (answer is { } json && json.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            throw new OtomoException(
                Bounded(error, "code", 64) ?? "cli_account_helper_failed",
                Bounded(error, "message", 400) ?? "The CLI account helper reported an error.",
                409);
        }
        if (answer is null)
        {
            throw new OtomoException("cli_account_helper_failed",
                result.TimedOut ? "The CLI account helper did not finish in time." : $"The CLI account helper ended with exit code {result.ExitCode} and no answer.", 502);
        }
        return answer.Value;
    }

    /// <summary>The last line of <paramref name="stdout"/> that is a JSON object, or null.</summary>
    public static JsonElement? LastJson(string stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var text = stdout.Length > MaxAnswerLength ? stdout[^MaxAnswerLength..] : stdout;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (!line.StartsWith('{'))
            {
                continue;
            }
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // Not the answer; keep looking.
            }
        }
        return null;
    }

    /// <summary>A string property, cut to <paramref name="max"/> characters; null when absent or not a string.</summary>
    public static string? Bounded(JsonElement element, string name, int max) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text.Length > max ? text[..max] : text
            : null;

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
