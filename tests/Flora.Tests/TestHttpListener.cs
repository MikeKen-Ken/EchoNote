using System.Net;
using System.Net.Sockets;

namespace Flora.Tests;

/// Starts a loopback HttpListener on an ephemeral free port with retry protection against
/// transient port races and Windows Hyper-V/WinNAT excluded port ranges on CI runners.
internal static class TestHttpListener
{
    public static HttpListener Start(out string prefix, string host = "127.0.0.1")
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var listener = new HttpListener();
            var candidate = $"http://{host}:{port}/";
            listener.Prefixes.Add(candidate);
            try
            {
                listener.Start();
                prefix = candidate;
                return listener;
            }
            catch (HttpListenerException) when (attempt < 19)
            {
                listener.Close();
            }
        }

        throw new InvalidOperationException("Could not bind a free loopback port for test HttpListener.");
    }
}
