namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>TCP ports for the embedded server: on <c>127.0.0.1</c>, and on every interface while other devices may connect (D48).</summary>
public interface ILoopbackPorts
{
    /// <summary>A port that is free now.</summary>
    int Allocate();

    /// <summary>Whether <paramref name="port"/> can be bound now.</summary>
    bool IsFree(int port);

    /// <summary>Whether <paramref name="port"/> can be bound on <c>0.0.0.0</c> now.</summary>
    bool IsFreeOnAllInterfaces(int port);
}
