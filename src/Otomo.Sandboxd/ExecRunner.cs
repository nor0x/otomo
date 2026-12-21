using System.Diagnostics;
using System.Text;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// <c>POST /v1/exec</c>: runs <c>bash -lc &lt;command&gt;</c>, waits for it with a timeout and returns its output, each
/// stream capped at <c>maxOutputBytes</c> (the rest is read and dropped, <c>truncated</c> is set). A timeout or a
/// client that goes away kills the whole process group.
/// </summary>
public sealed class ExecRunner(Launcher launcher, TimeProvider time)
{
    /// <summary>How long output may keep coming after the process exited (background children holding the pipes).</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    public async Task<ExecResult> RunAsync(ExecRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            throw SandboxdException.BadRequest("invalid_request", "command is required.");
        }
        var timeoutSeconds = request.TimeoutSeconds ?? SandboxdApi.DefaultExecTimeoutSeconds;
        if (timeoutSeconds is < 1 or > SandboxdApi.MaxExecTimeoutSeconds)
        {
            throw SandboxdException.BadRequest("invalid_request", $"timeoutSeconds must be between 1 and {SandboxdApi.MaxExecTimeoutSeconds}.");
        }
        var maxOutput = request.MaxOutputBytes ?? SandboxdApi.DefaultMaxOutputBytes;
        if (maxOutput < 0)
        {
            throw SandboxdException.BadRequest("invalid_request", "maxOutputBytes must not be negative.");
        }

        var info = launcher.Create(Launcher.Shell(request.Command), request.Cwd, request.Env, request.EnvFiles);
        var started = time.GetTimestamp();
        using var process = Process.Start(info) ?? throw new SandboxdException("The process could not be started.");
        using var stdout = new BoundedBuffer(maxOutput);
        using var stderr = new BoundedBuffer(maxOutput);
        using var drain = new CancellationTokenSource();
        var pumps = Task.WhenAll(
            stdout.PumpAsync(process.StandardOutput.BaseStream, drain.Token),
            stderr.PumpAsync(process.StandardError.BaseStream, drain.Token));

        await WriteStdinAsync(process, request.Stdin, ct);

        var timedOut = false;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct))
        {
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeout.IsCancellationRequested;
                Launcher.KillTree(process);
                await process.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();
            }
        }

        try
        {
            await pumps.WaitAsync(DrainTimeout, time, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            // Something in the background still holds the pipes: stop reading.
            await drain.CancelAsync();
            try
            {
                await pumps;
            }
            catch (OperationCanceledException)
            {
                // Drained as far as we wait.
            }
        }

        return new ExecResult(
            process.ExitCode,
            stdout.ToText(),
            stderr.ToText(),
            (long)time.GetElapsedTime(started).TotalMilliseconds,
            timedOut,
            stdout.Truncated || stderr.Truncated);
    }

    internal static async Task WriteStdinAsync(Process process, string? stdin, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrEmpty(stdin))
            {
                await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(stdin), ct);
            }
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process does not read its input (or already exited).
        }
    }
}

/// <summary>Collects up to <c>limit</c> bytes of a stream and drops the rest.</summary>
internal sealed class BoundedBuffer(int limit) : IDisposable
{
    private readonly MemoryStream _data = new();

    public bool Truncated { get; private set; }

    public async Task PumpAsync(Stream source, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            var room = limit - (int)_data.Length;
            if (read > room)
            {
                Truncated = true;
            }
            if (room > 0)
            {
                _data.Write(buffer, 0, Math.Min(room, read));
            }
        }
    }

    public string ToText() => Encoding.UTF8.GetString(_data.GetBuffer(), 0, (int)_data.Length);

    public void Dispose() => _data.Dispose();
}
