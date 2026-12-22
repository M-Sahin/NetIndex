using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>An HTTP listener on this machine that remembers every connection.</summary>
internal sealed class LoopbackListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentQueue<string> _connections = new();

    public LoopbackListener()
    {
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public string BaseUrl { get; }

    public IReadOnlyCollection<string> Connections => _connections;

    public void Dispose() => _listener.Dispose();

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
            {
                return;
            }

            using (client)
            {
                var buffer = new byte[2048];
                _connections.Enqueue("connected");
                try
                {
                    var read = await client.GetStream().ReadAsync(buffer);
                    _connections.Enqueue(Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0]);
                    await client.GetStream().WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
                catch (IOException)
                {
                    // The connection itself is what counts.
                }
            }
        }
    }
}
