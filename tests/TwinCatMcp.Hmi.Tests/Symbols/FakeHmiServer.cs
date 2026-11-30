using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace TwinCatMcp.Hmi.Tests.Symbols;

/// <summary>
/// A one-connection WebSocket server on 127.0.0.1 that records the request and answers with canned messages. Like
/// TcHmiSrv 14.x it never answers the close handshake, so a client that waits for it shows up as slow.
/// </summary>
internal sealed class FakeHmiServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task _serve;

    public FakeHmiServer(Func<string, IEnumerable<string>> answer)
    {
        _listener.Start();
        _serve = Task.Run(() => ServeAsync(answer));
    }

    public string Endpoint => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public List<string> Requests { get; } = [];

    private async Task ServeAsync(Func<string, IEnumerable<string>> answer)
    {
        using var client = await _listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var key = await ReadHandshakeKeyAsync(stream);
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));

        using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
        var request = Encoding.UTF8.GetString(buffer, 0, received.Count);
        lock (Requests) Requests.Add(request);
        foreach (var message in answer(request))
            await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        // Hold the connection open without answering the client's close frame.
        await Task.Delay(TimeSpan.FromSeconds(5));
    }

    private static async Task<string> ReadHandshakeKeyAsync(NetworkStream stream)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
            header.Append((char)one[0]);
        var line = header.ToString().Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
        return line["Sec-WebSocket-Key:".Length..].Trim();
    }

    public void Dispose()
    {
        _listener.Stop();
        _ = _serve.ContinueWith(t => t.Exception, TaskScheduler.Default);
    }
}
