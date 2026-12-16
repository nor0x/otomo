using System.Net;
using System.Net.Sockets;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary><see cref="ILoopbackPorts"/> by binding a listener on <c>127.0.0.1</c> (or <c>0.0.0.0</c>) and closing it again.</summary>
public sealed class LoopbackPorts : ILoopbackPorts
{
    public int Allocate()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    public bool IsFree(int port) => CanBind(IPAddress.Loopback, port);

    public bool IsFreeOnAllInterfaces(int port) => CanBind(IPAddress.Any, port);

    private static bool CanBind(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }
    }
}
