using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Harness.Testing;

/// <summary>
/// Ports for what a test starts later or expects nobody on. They lie below the range that every system gives to whoever
/// asks for any port (from 32768 on Linux, 49152 on Windows and macOS): a probed port of that range was taken by another
/// test before its own test used it.
/// </summary>
internal static class FreePort
{
    private const int First = 20_000;
    private const int End = 32_000;

    public static int Next()
    {
        while (true)
        {
            // at random, so test processes that run side by side do not try the same ones
            var port = RandomNumberGenerator.GetInt32(First, End);
            using var probe = new TcpListener(IPAddress.Loopback, port);
            try
            {
                probe.Start();
                return port;
            }
            catch (SocketException)
            {
                // in use or reserved: another one
            }
        }
    }
}
