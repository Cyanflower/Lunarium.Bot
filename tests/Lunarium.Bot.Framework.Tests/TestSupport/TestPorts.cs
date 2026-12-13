using System.Net;
using System.Net.Sockets;

namespace Lunarium.Bot.Framework.Tests.TestSupport;

internal static class TestPorts
{
    public static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
