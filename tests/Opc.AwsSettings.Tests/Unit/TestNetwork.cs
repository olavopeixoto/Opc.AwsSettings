using System.Net;
using System.Net.Sockets;

namespace Opc.AwsSettings.Tests.Unit;

internal static class TestNetwork
{
    public static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
