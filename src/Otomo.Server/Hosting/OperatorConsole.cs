namespace Otomo.Server.Hosting;

/// <summary>
/// Messages for the person running the server that must not become log events, because log events are stored, shown
/// in the UI and exported in diagnostics bundles (spec 18): the generated setup token (spec 03 §6). Writes to stderr,
/// which <c>docker logs</c> and journald show.
/// </summary>
public class OperatorConsole
{
    public virtual void WriteLine(string message) => Console.Error.WriteLine(message);
}
