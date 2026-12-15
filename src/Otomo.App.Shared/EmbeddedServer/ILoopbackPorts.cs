namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>TCP ports on <c>127.0.0.1</c> for the embedded server.</summary>
public interface ILoopbackPorts
{
    /// <summary>A port that is free now.</summary>
    int Allocate();

    /// <summary>Whether <paramref name="port"/> can be bound now.</summary>
    bool IsFree(int port);
}
