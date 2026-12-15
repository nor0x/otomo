namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>Starts the bundled <c>otomo-server</c>, or finds one kept running from an earlier app run (spec 21 §5.4).</summary>
public interface IServerProcessLauncher
{
    /// <summary>
    /// Starts <c>otomo-server</c> with <paramref name="arguments"/> and sends each line it writes to standard output or
    /// standard error to <paramref name="onOutput"/> (from any thread).
    /// </summary>
    /// <exception cref="EmbeddedServerNotFoundException">The app contains no <c>otomo-server</c>.</exception>
    IServerProcess Start(IReadOnlyList<string> arguments, Action<string> onOutput);

    /// <summary>The running <c>otomo-server</c> process with ID <paramref name="processId"/>, or null if there is none.</summary>
    IServerProcess? Attach(int processId);
}

/// <summary>A running <c>otomo-server</c> process.</summary>
public interface IServerProcess : IDisposable
{
    int Id { get; }

    /// <summary>Completes when the process has exited, with its exit code when it is known (not for attached processes).</summary>
    Task<int?> Exited { get; }

    /// <summary>Ends the process at once (with its child processes, where the platform can).</summary>
    void Kill();
}

/// <summary>The app contains no <c>otomo-server</c> executable.</summary>
public sealed class EmbeddedServerNotFoundException : Exception
{
    public EmbeddedServerNotFoundException()
        : base("otomo-server was not found.")
    {
    }

    public EmbeddedServerNotFoundException(string message)
        : base(message)
    {
    }

    public EmbeddedServerNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
