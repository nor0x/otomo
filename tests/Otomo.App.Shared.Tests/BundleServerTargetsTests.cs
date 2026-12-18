using System.Diagnostics;
using Otomo.App.Shared.EmbeddedServer;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// <c>BundleServer.targets</c> (spec 21 NA-06, D40), run by MSBuild on a stand-in head that imports
/// <c>Otomo.App.Heads.props</c> as the real heads do. Only the prebuilt path runs here: publishing the real server
/// takes minutes and is covered by <c>scripts/publish-desktop.sh</c> and <c>scripts/test-native-linux.sh --published</c>.
/// </summary>
public sealed class BundleServerTargetsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "otomo-na06-" + Guid.CreateVersion7().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public BundleServerTargetsTests()
    {
        Directory.CreateDirectory(_folder);
        var heads = Path.Combine(RepoRoot(), "src", "Otomo.App.Shared", "Otomo.App.Heads.props");
        File.WriteAllText(Path.Combine(_folder, "Probe.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="{heads}" />
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private string Publish => Path.Combine(_folder, "publish");

    [Fact]
    public async Task A_prebuilt_server_lands_where_the_locator_looks_and_replaces_an_older_one()
    {
        var rid = EmbeddedServerLocator.RuntimeId;
        var prebuilt = Prebuilt(EmbeddedServerLocator.ExecutableName);
        var stale = Path.Combine(Publish, "server", rid, "from-an-older-server.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        await File.WriteAllTextAsync(stale, "old", Ct);

        var (exit, output) = await BundleAsync($"-p:RuntimeIdentifier={rid}", $"-p:OtomoServerPrebuiltDir={prebuilt}");

        exit.ShouldBe(0, output);
        // The locator's first candidate, relative to the app folder, is where the target put the executable.
        var relative = Path.GetRelativePath(AppContext.BaseDirectory, EmbeddedServerLocator.Candidates()[0]);
        File.Exists(Path.Combine(Publish, relative)).ShouldBeTrue(output);
        File.Exists(Path.Combine(Publish, "server", rid, "native", "libsomething.so")).ShouldBeTrue("the whole folder is copied");
        File.Exists(stale).ShouldBeFalse("files of an older server do not stay behind");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(Publish, relative)).HasFlag(UnixFileMode.UserExecute).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("linux-x64", "otomo-server")]
    [InlineData("linux-arm64", "otomo-server")]
    [InlineData("osx-arm64", "otomo-server")]
    [InlineData("win-x64", "otomo-server.exe")]
    public async Task Each_desktop_runtime_gets_its_own_folder_and_executable_name(string rid, string executable)
    {
        var (exit, output) = await BundleAsync($"-p:RuntimeIdentifier={rid}", $"-p:OtomoServerPrebuiltDir={Prebuilt(executable)}");

        exit.ShouldBe(0, output);
        File.Exists(Path.Combine(Publish, "server", rid, executable)).ShouldBeTrue(output);
    }

    [Fact]
    public async Task A_prebuilt_folder_without_the_executable_fails()
    {
        var (exit, output) = await BundleAsync("-p:RuntimeIdentifier=win-x64", $"-p:OtomoServerPrebuiltDir={Prebuilt("otomo-server")}");

        exit.ShouldNotBe(0);
        output.ShouldContain("has no otomo-server.exe");
    }

    [Fact]
    public async Task A_runtime_without_an_otomo_server_fails()
    {
        var (exit, output) = await BundleAsync("-p:RuntimeIdentifier=linux-musl-x64", $"-p:OtomoServerPrebuiltDir={Prebuilt("otomo-server")}");

        exit.ShouldNotBe(0);
        output.ShouldContain("there is no otomo-server for the runtime ID 'linux-musl-x64'");
        Directory.Exists(Path.Combine(Publish, "server")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("-p:OtomoBundleServer=false")]
    [InlineData("-p:TargetPlatformIdentifier=android")]
    [InlineData("-p:TargetPlatformIdentifier=ios")]
    public async Task Mobile_heads_and_an_opt_out_bundle_nothing(string property)
    {
        var (exit, output) = await BundleAsync("-p:RuntimeIdentifier=linux-x64", property, $"-p:OtomoServerPrebuiltDir={Prebuilt("otomo-server")}");

        exit.ShouldBe(0, output);
        Directory.Exists(Path.Combine(Publish, "server")).ShouldBeFalse();
    }

    [Fact]
    public async Task Without_a_runtime_id_nothing_is_bundled()
    {
        var (exit, output) = await BundleAsync($"-p:OtomoServerPrebuiltDir={Prebuilt("otomo-server")}");

        exit.ShouldBe(0, output);
        Directory.Exists(Path.Combine(Publish, "server")).ShouldBeFalse();
    }

    [Fact]
    public async Task The_destination_can_be_overridden()
    {
        var target = Path.Combine(_folder, "Contents", "MonoBundle", "server", "osx-arm64");

        var (exit, output) = await BundleAsync("-p:RuntimeIdentifier=osx-arm64", $"-p:OtomoServerBundleDir={target}",
            $"-p:OtomoServerPrebuiltDir={Prebuilt("otomo-server")}");

        exit.ShouldBe(0, output);
        File.Exists(Path.Combine(target, "otomo-server")).ShouldBeTrue(output);
        Directory.Exists(Path.Combine(Publish, "server")).ShouldBeFalse();
    }

    /// <summary>A stand-in for a published otomo-server: the executable and a nested native library.</summary>
    private string Prebuilt(string executable)
    {
        var folder = Path.Combine(_folder, "prebuilt-" + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "native"));
        var path = Path.Combine(folder, executable);
        File.WriteAllText(path, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(folder, "native", "libsomething.so"), "");
        return folder;
    }

    /// <summary>Runs only the target, as the head's Publish would after its own publish.</summary>
    private async Task<(int Exit, string Output)> BundleAsync(params string[] properties)
    {
        var info = new ProcessStartInfo(Dotnet())
        {
            WorkingDirectory = _folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in (string[])["msbuild", "Probe.csproj", "-t:BundleOtomoServer", "-nologo", "-v:m", "-nodeReuse:false",
                     $"-p:PublishDir={Publish}{Path.DirectorySeparatorChar}", .. properties])
        {
            info.ArgumentList.Add(argument);
        }
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>The dotnet host that runs these tests (the SDK's), or <c>dotnet</c> on the PATH.</summary>
    private static string Dotnet()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host))
        {
            return host;
        }
        // <root>/shared/Microsoft.NETCore.App/<version>/ → <root>/dotnet
        var root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var dotnet = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(dotnet) ? dotnet : "dotnet";
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "otomo.apps.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("otomo.apps.slnx not found above " + AppContext.BaseDirectory);
    }
}
