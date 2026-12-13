using System.Runtime.InteropServices;

namespace Otomo.Sandboxd;

/// <summary>The few libc calls .NET does not offer: signals to process groups.</summary>
internal static partial class Native
{
    public const int SIGHUP = 1;
    public const int SIGINT = 2;
    public const int SIGKILL = 9;
    public const int SIGTERM = 15;

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int SysKill(int pid, int signal);

    public static int? ParseSignal(string? name) => name?.ToUpperInvariant() switch
    {
        "SIGHUP" or "HUP" => SIGHUP,
        "SIGINT" or "INT" => SIGINT,
        "SIGKILL" or "KILL" => SIGKILL,
        "SIGTERM" or "TERM" => SIGTERM,
        _ => null,
    };

    /// <summary>
    /// Signals the process group led by <paramref name="pid"/> (processes are started with <c>setsid</c>), falling back
    /// to the process alone when it has no group of its own. Returns false when nothing was signalled.
    /// </summary>
    public static bool SignalGroup(int pid, int signal)
    {
        if (pid <= 0)
        {
            return false;
        }
        return SysKill(-pid, signal) == 0 || SysKill(pid, signal) == 0;
    }

    public static bool IsAlive(int pid) => pid > 0 && SysKill(pid, 0) == 0;
}
