using System.Diagnostics;
using Otomo.TestKit;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// Docker for the <c>Category=Docker</c> tests (spec 09 §10): they skip only when no engine answers, and fail instead when
/// <c>OTOMO_TESTS_REQUIRE_DOCKER=true</c> (CI on Linux). Uses the <c>docker</c> CLI (Podman's works too).
/// </summary>
public static class DockerTestEngine
{
    public const string BaseImage = "otomo-sandbox-base:dev";
    public const string FullImage = "otomo-sandbox-full:dev";

    private static readonly Lazy<Task<bool>> Available = new(async () =>
        OperatingSystem.IsLinux() && (await TryRunAsync(["version", "--format", "{{.Server.Version}}"], TimeSpan.FromSeconds(20), CancellationToken.None)).ExitCode == 0);

    private static readonly Lazy<Task<string?>> BaseImageBuild = new(BuildBaseImageAsync);

    /// <summary>Skips the test when no engine answers (fails with <c>OTOMO_TESTS_REQUIRE_DOCKER=true</c>).</summary>
    public static async Task RequireAsync()
    {
        var available = await Available.Value;
        if (!available && Environment.GetEnvironmentVariable("OTOMO_TESTS_REQUIRE_DOCKER") == "true")
        {
            throw new InvalidOperationException("OTOMO_TESTS_REQUIRE_DOCKER is set, but no container engine answers.");
        }
        Assert.SkipUnless(available, "Sandbox Docker tests need a container engine, and none was found.");
    }

    /// <summary>The base image, built from the repository once per test run when it is missing.</summary>
    public static async Task<string> RequireBaseImageAsync()
    {
        await RequireAsync();
        var error = await BaseImageBuild.Value;
        if (error is not null)
        {
            throw new InvalidOperationException("Building " + BaseImage + " failed:\n" + error);
        }
        return BaseImage;
    }

    public static async Task<bool> ImageExistsAsync(string image) => (await TryRunAsync(["image", "inspect", image], TimeSpan.FromSeconds(30), CancellationToken.None)).ExitCode == 0;

    public static async Task<string> RunAsync(string[] args, CancellationToken ct, TimeSpan? timeout = null)
    {
        var (exit, stdout, stderr) = await TryRunAsync(args, timeout ?? TimeSpan.FromMinutes(2), ct);
        return exit == 0 ? stdout.Trim() : throw new InvalidOperationException($"docker {string.Join(' ', args)} failed ({exit}): {stderr}");
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> TryRunAsync(string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = RepoPaths.Root };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, "", ex.Message);
        }
        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                return (process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return (-1, "", $"docker {string.Join(' ', args)} timed out after {timeout}.");
            }
        }
    }

    private static async Task<string?> BuildBaseImageAsync()
    {
        if (await ImageExistsAsync(BaseImage))
        {
            return null;
        }
        var (exit, stdout, stderr) = await TryRunAsync(["build", "-f", "sandbox/images/base/Dockerfile", "-t", BaseImage, "."], TimeSpan.FromMinutes(20), CancellationToken.None);
        return exit == 0 ? null : stdout + stderr;
    }
}
