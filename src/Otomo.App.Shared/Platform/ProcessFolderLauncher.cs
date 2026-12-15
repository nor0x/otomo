using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// "Open data folder" on Windows (<c>explorer.exe</c>) and macOS (<c>open</c>): the default <see cref="IFolderLauncher"/>
/// of the desktop heads that do not register their own (spec 21 §9.1, NA-08). The GTK4 head uses GTK's launcher.
/// </summary>
public sealed class ProcessFolderLauncher : IFolderLauncher
{
    public Task OpenFolderAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ct.ThrowIfCancellationRequested();
        var os = OperatingSystem.IsWindows() ? OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? OSPlatform.OSX
            : throw new PlatformNotSupportedException("This platform's head opens folders itself.");
        using var process = Process.Start(StartInfo(path, os));
        return Task.CompletedTask;
    }

    /// <summary>The program that opens <paramref name="path"/>, an absolute folder the app chose, on <paramref name="os"/>.</summary>
    public static ProcessStartInfo StartInfo(string path, OSPlatform os)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The folder must be an absolute path.", nameof(path));
        }
        var program = os == OSPlatform.Windows ? "explorer.exe"
            : os == OSPlatform.OSX ? "open"
            : throw new PlatformNotSupportedException("This platform's head opens folders itself.");
        // Never a shell: the path is one argument, whatever it contains.
        var info = new ProcessStartInfo(program) { UseShellExecute = false };
        info.ArgumentList.Add(path);
        return info;
    }
}
