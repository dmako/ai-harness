using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Harness.Integration.Registries;

/// <summary>
/// A chart repository or OCI registry on a free loopback port (TASK-0304): it answers what the test puts at each path
/// and records every request, header lines included. With a CA it serves https with a certificate from it.
/// </summary>
internal sealed class ChartServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2? _certificate;
    private readonly Task _serving;

    public ChartServer(TestAuthority? authority = null)
    {
        _certificate = authority?.Issue();
        _listener.Start();
        _serving = ServeAsync();
    }

    public string Host => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public string Url => $"{(_certificate is null ? "http" : "https")}://{Host}";

    /// <summary>What is at a path: the status line's rest with further header lines, and the body.</summary>
    public ConcurrentDictionary<string, (string Head, byte[] Body)> Answers { get; } = new(StringComparer.Ordinal);

    /// <summary>The whole head of each request.</summary>
    public ConcurrentQueue<string> Requests { get; } = [];

    public void Serve(string path, byte[] body, string head = "200 OK") => Answers[path] = (head, body);

    public void Serve(string path, string body, string head = "200 OK") =>
        Serve(path, Encoding.UTF8.GetBytes(body), head);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _serving;
        _listener.Dispose();
        _stop.Dispose();
        _certificate?.Dispose();
    }

    private async Task ServeAsync()
    {
        List<Task> clients = [];
        try
        {
            while (true)
            {
                clients.Add(ClientAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // the test is over
        }

        await Task.WhenAll(clients);
    }

    private async Task ClientAsync(TcpClient client)
    {
        using var connection = client;
        try
        {
            await using Stream stream = _certificate is null ? client.GetStream() : new SslStream(client.GetStream());
            if (stream is SslStream tls)
            {
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificate = _certificate },
                    _stop.Token
                );
            }

            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            List<string> lines = [];
            while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
            {
                lines.Add(line);
            }

            if (lines.Count is 0)
            {
                return;
            }

            Requests.Enqueue(string.Join('\n', lines));
            var (head, body) = Answers.GetValueOrDefault(lines[0].Split(' ')[1], ("404 Not Found", []));
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {head}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
                ),
                _stop.Token
            );
            await stream.WriteAsync(body, _stop.Token);
        }
        catch (Exception error)
            when (error is OperationCanceledException or IOException or AuthenticationException or SocketException)
        {
            // the client refused the certificate or left, or the test is over
        }
    }
}
