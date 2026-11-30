using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace TwinCatMcp.Hmi.Tests.Preview;

/// <summary>
/// A loopback HTTP server for preview tests: fixed pages from memory, 404 for everything else, and a WebSocket
/// echo at /ws (a stand-in for the TcHmi server socket). No TwinCAT needed.
/// </summary>
internal sealed class PreviewTestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, (string ContentType, string Body)> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<HttpListenerContext, Task>> _handlers = new(StringComparer.Ordinal);
    private readonly Task _loop;

    public PreviewTestServer()
    {
        Port = FreePort();
        BaseUrl = $"http://127.0.0.1:{Port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string BaseUrl { get; }

    public ConcurrentQueue<string> Requests { get; } = new();

    public void Map(string path, string body, string contentType = "text/html; charset=utf-8")
        => _routes[path] = (contentType, body);

    /// <summary>Answers <paramref name="path"/> only after <paramref name="delay"/> (a resource that never loads in time).</summary>
    public void MapSlow(string path, TimeSpan delay)
        => _handlers[path] = async context =>
        {
            await Task.Delay(delay);
            context.Response.StatusCode = 200;
            context.Response.Close();
        };

    /// <summary>Redirects <paramref name="path"/> to <paramref name="location"/>.</summary>
    public void MapRedirect(string path, string location)
        => _handlers[path] = context =>
        {
            context.Response.StatusCode = 302;
            context.Response.RedirectLocation = location;
            context.Response.Close();
            return Task.CompletedTask;
        };

    /// <summary>Serves <paramref name="path"/> as a file attachment named <paramref name="fileName"/>.</summary>
    public void MapDownload(string path, string fileName)
        => _handlers[path] = async context =>
        {
            var bytes = new byte[4096];
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/octet-stream";
            context.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        };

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

    private static int FreePort()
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
        Requests.Enqueue(path);
        try
        {
            if (path == "/ws" && context.Request.IsWebSocketRequest)
            {
                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                await EchoAsync(ws);
                return;
            }
            if (_handlers.TryGetValue(path, out var handler))
            {
                await handler(context);
                return;
            }
            if (_routes.TryGetValue(path, out var route))
            {
                var bytes = Encoding.UTF8.GetBytes(route.Body);
                context.Response.StatusCode = 200;
                context.Response.ContentType = route.ContentType;
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
            }
            context.Response.Close();
        }
        catch
        {
            // The browser went away mid-request; nothing to do in a test server.
        }
    }

    private static async Task EchoAsync(WebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return;
            }
            await ws.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, CancellationToken.None);
        }
    }
}

/// <summary>A test that needs Edge or Chrome; skipped cleanly on a machine without one.</summary>
public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "The HMI preview browser tests run on Windows.";
        else if (HmiPreviewBrowserTestEnvironment.BrowserPath is null)
            Skip = "No Microsoft Edge or Google Chrome is installed.";
    }
}

internal static class HmiPreviewBrowserTestEnvironment
{
    public static readonly string? BrowserPath = TwinCatMcp.Hmi.Preview.HmiPreviewBrowser.LocateBrowser();
}
