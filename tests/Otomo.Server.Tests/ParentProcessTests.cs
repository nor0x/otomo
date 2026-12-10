using System.Diagnostics;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-01: the real <c>otomo-server</c> binary starts with CLI flags and stops when its parent exits.</summary>
public sealed class ParentProcessTests
{
    [Fact]
    public async Task Server_stops_when_the_parent_process_exits()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a POSIX `sleep` process as the parent.");
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Directory.CreateTempSubdirectory("otomo-pid-").FullName;
        using var parent = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        var server = Path.Combine(AppContext.BaseDirectory, "otomo-server.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { server, "--data-dir", dataDir, "--urls", "http://127.0.0.1:0", "--parent-pid", parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        try
        {
            var output = new System.Text.StringBuilder();
            var started = new TaskCompletionSource();
            process.OutputDataReceived += (_, e) =>
            {
                lock (output) { output.AppendLine(e.Data); }
                if (e.Data?.Contains("Application started", StringComparison.Ordinal) == true)
                {
                    started.TrySetResult();
                }
            };
            process.ErrorDataReceived += (_, e) => { lock (output) { output.AppendLine(e.Data); } };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await started.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
            process.HasExited.ShouldBeFalse();

            parent.Kill();
            var stopwatch = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3), output.ToString());
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            Directory.Delete(dataDir, recursive: true);
        }
    }
}
