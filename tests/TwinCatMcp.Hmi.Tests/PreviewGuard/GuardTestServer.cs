using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwinCatMcp.Hmi.Tests.PreviewGuard;

/// <summary>
/// A loopback stand-in for the TcHmi server: serves the fixture page, records every frame and HTTP request that
/// reaches it, and answers each JSON request on /ws the way the server does (same id and request type, one result
/// per command with a readValue). No TwinCAT needed.
/// </summary>
internal sealed class GuardTestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public GuardTestServer(string page)
    {
        Page = page;
        Port = FreePort();
        BaseUrl = $"http://127.0.0.1:{Port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string Page { get; }

    public int Port { get; }

    public string BaseUrl { get; }

    /// <summary>Text frames the socket received, in order.</summary>
    public ConcurrentQueue<string> Frames { get; } = new();

    /// <summary>Binary frames the socket received.</summary>
    public int BinaryFrames;

    /// <summary>"METHOD /path" of every HTTP request.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            await _loop;
        }
        catch
        {
        }
    }

    internal static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var path = context.Request.Url!.AbsolutePath;
        Requests.Enqueue(context.Request.HttpMethod + " " + path);
        try
        {
            if (path == "/ws" && context.Request.IsWebSocketRequest)
            {
                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                await ServeSocketAsync(ws);
                return;
            }
            var bytes = path == "/page.html" ? Encoding.UTF8.GetBytes(Page) : path == "/data.json" ? "{\"ok\":true}"u8.ToArray() : null;
            if (bytes is null)
            {
                context.Response.StatusCode = path == "/post" ? 200 : 404;
            }
            else
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = path.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "text/html; charset=utf-8";
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            context.Response.Close();
        }
        catch
        {
            // The browser went away mid-request.
        }
    }

    private async Task ServeSocketAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        while (ws.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                Interlocked.Increment(ref BinaryFrames);
                continue;
            }
            var text = Encoding.UTF8.GetString(message.ToArray());
            Frames.Enqueue(text);
            var answer = Answer(text);
            if (answer is not null)
                await ws.SendAsync(Encoding.UTF8.GetBytes(answer), WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }

    private static string? Answer(string text)
    {
        try
        {
            var request = JsonNode.Parse(text) as JsonObject;
            if (request is null)
                return null;
            var commands = new JsonArray();
            if (request["commands"] is JsonArray list)
            {
                foreach (var c in list)
                    commands.Add(new JsonObject { ["symbol"] = c?["symbol"]?.DeepClone(), ["readValue"] = 42 });
            }
            return new JsonObject { ["requestType"] = request["requestType"]?.DeepClone(), ["id"] = request["id"]?.DeepClone(), ["commands"] = commands }.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
