using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// Starts <c>otomo-server</c> with <see cref="Process"/>, which works the same on Windows, macOS and Linux; the mobile
/// heads never register it (they host no server, D2). The working folder is the server's own, so it finds its
/// <c>appsettings.json</c>; standard input is not passed on.
/// </summary>
[UnsupportedOSPlatform("ios")]
[UnsupportedOSPlatform("android")]
[UnsupportedOSPlatform("tvos")]
public sealed partial class ProcessServerLauncher(ILogger<ProcessServerLauncher> logger) : IServerProcessLauncher
{
    /// <summary>How often an attached process (not a child of this app) is checked for its exit.</summary>
    public static readonly TimeSpan AttachedPollInterval = TimeSpan.FromSeconds(1);

    public IServerProcess Start(IReadOnlyList<string> arguments, Action<string> onOutput)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(onOutput);
        var executable = EmbeddedServerLocator.Find()
            ?? throw new EmbeddedServerNotFoundException($"otomo-server was not found; looked at: {string.Join(", ", EmbeddedServerLocator.Candidates())}");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable),
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        try
        {
            process.OutputDataReceived += (_, e) => Forward(e.Data, onOutput);
            process.ErrorDataReceived += (_, e) => Forward(e.Data, onOutput);
            if (!process.Start())
            {
                throw new InvalidOperationException("otomo-server did not start.");
            }
            LogStarted(logger, executable, process.Id);
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new ChildProcess(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public IServerProcess? Attach(int processId)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return null;
        }
        try
        {
            // A process ID can be reused: only an otomo-server process is the one the app kept running.
            if (process.HasExited || !process.ProcessName.StartsWith("otomo-server", StringComparison.Ordinal))
            {
                process.Dispose();
                return null;
            }
        }
        catch (InvalidOperationException)
        {
            process.Dispose();
            return null;
        }
        return new AttachedProcess(process);
    }

    private static void Forward(string? line, Action<string> onOutput)
    {
        if (line is not null)
        {
            onOutput(line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Started {Executable} as process {ProcessId}")]
    private static partial void LogStarted(ILogger logger, string executable, int processId);

    private sealed class ChildProcess : IServerProcess
    {
        private readonly Process _process;

        public ChildProcess(Process process)
        {
            _process = process;
            Id = process.Id;
            Exited = WaitAsync(process);
        }

        public int Id { get; }

        public Task<int?> Exited { get; }

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }

        public void Dispose() => _process.Dispose();

        private static async Task<int?> WaitAsync(Process process)
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    private sealed class AttachedProcess : IServerProcess
    {
        private readonly Process _process;
        private readonly CancellationTokenSource _disposed = new();

        public AttachedProcess(Process process)
        {
            _process = process;
            Id = process.Id;
            Exited = WaitAsync();
        }

        public int Id { get; }

        public Task<int?> Exited { get; }

        public void Kill()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }

        public void Dispose()
        {
            _disposed.Cancel();
            _disposed.Dispose();
            _process.Dispose();
        }

        // Not a child of this app: the exit cannot be awaited, so it is polled.
        private async Task<int?> WaitAsync()
        {
            var ct = _disposed.Token;
            try
            {
                while (true)
                {
                    _process.Refresh();
                    if (_process.HasExited)
                    {
                        return null;
                    }
                    await Task.Delay(AttachedPollInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }
}
