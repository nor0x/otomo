using System.Net;
using System.Net.Sockets;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary><see cref="ILoopbackPorts"/> by binding a listener on <c>127.0.0.1</c> and closing it again.</summary>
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

    public bool IsFree(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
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
