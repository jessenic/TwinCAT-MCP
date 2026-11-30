using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// A headless Edge for the opt-in layout tests, driven over the DevTools protocol. Test-only and deliberately small:
/// the product's preview browser lives elsewhere. Rules it keeps:
/// <list type="bullet">
/// <item>its profile is a fresh folder under %LOCALAPPDATA%\TwinCatMcp\layout-test-edge\, and on dispose it ends the
/// process tree it started plus any msedge.exe whose command line names that folder, then deletes the folder;</item>
/// <item>it only sends Page, Runtime and Emulation commands (never Input.*);</item>
/// <item>before any navigation it installs a script that drops WebSocket messages carrying a <c>writeValue</c>, so a
/// page under test cannot write PLC symbols through its server even if one were writable;</item>
/// <item>every HTTP request the page makes is paused (CDP Fetch) and only let through to the one loopback origin the
/// test names (never port 3003), and the page may only open WebSockets to its own host, so a page can't reach
/// the IDE's default engineering server or anything else.</item>
/// </list>
/// </summary>
internal sealed class LayoutTestEdge : IAsyncDisposable
{
    public const string EdgeVariable = "TWINCAT_HMI_PREVIEW_EDGE";
    public const string DefaultEdge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

    /// <summary>The IDE's default engineering server port (often a real project's server); never reached by any test.</summary>
    public const int ForbiddenPort = 3003;

    private const string WriteGuard = """
        (() => {
          const blocked = (window.__layoutTestBlockedWrites = window.__layoutTestBlockedWrites || []);
          const send = WebSocket.prototype.send;
          WebSocket.prototype.send = function (data) {
            if (typeof data === 'string' && data.indexOf('writeValue') >= 0) {
              blocked.push(data.slice(0, 300));
              return;
            }
            return send.call(this, data);
          };
          const Native = WebSocket;
          window.WebSocket = class extends Native {
            constructor(url, protocols) {
              const u = new URL(url, location.href);
              if (u.host !== location.host || u.port === '3003') {
                blocked.push('socket ' + u.href);
                throw new DOMException('Blocked by the layout test', 'SecurityError');
              }
              super(url, protocols);
            }
          };
        })();
        """;

    private readonly Process _process;
    private readonly string _profile;
    private readonly Uri? _allowedOrigin;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentQueue<string> _blockedRequests = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _receiver;
    private int _nextId;
    private volatile Exception? _closed;

    private LayoutTestEdge(Process process, string profile, Uri? allowedOrigin)
    {
        _process = process;
        _profile = profile;
        _allowedOrigin = allowedOrigin;
    }

    public static string EdgePath => Environment.GetEnvironmentVariable(EdgeVariable) is { Length: > 1 } path && File.Exists(path) ? path : DefaultEdge;

    /// <summary>The Edge process, for tests that check crash handling and cleanup.</summary>
    public Process Process => _process;

    public string ProfileDirectory => _profile;

    /// <summary>URLs the request guard refused.</summary>
    public IReadOnlyCollection<string> BlockedRequests => _blockedRequests;

    /// <summary>
    /// Starts Edge. Pages may load file:, data: and about: URLs; http(s) only from <paramref name="allowedOrigin"/>,
    /// which must be a loopback origin and not port 3003.
    /// </summary>
    public static async Task<LayoutTestEdge> StartAsync(int width, int height, Uri? allowedOrigin = null)
    {
        if (allowedOrigin is not null && (!allowedOrigin.IsLoopback || allowedOrigin.Port == ForbiddenPort
                                          || (allowedOrigin.Scheme != Uri.UriSchemeHttp && allowedOrigin.Scheme != Uri.UriSchemeHttps)))
            throw new ArgumentException($"Only a loopback http(s) origin other than port {ForbiddenPort} is allowed, not {allowedOrigin}.", nameof(allowedOrigin));

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "layout-test-edge");
        var profile = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        var start = new ProcessStartInfo(EdgePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
                 {
                     "--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + profile, "--no-first-run",
                     "--no-default-browser-check", "--disable-extensions", "--disable-sync", $"--window-size={width},{height}", "about:blank",
                 })
            start.ArgumentList.Add(arg);
        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch
        {
            Directory.Delete(profile, recursive: true);
            throw;
        }
        if (process is null)
        {
            Directory.Delete(profile, recursive: true);
            throw new InvalidOperationException("Edge did not start.");
        }
        var edge = new LayoutTestEdge(process, profile, allowedOrigin);
        try
        {
            await edge.ConnectAsync();
            await edge.SendAsync("Fetch.enable", new JsonObject { ["patterns"] = new JsonArray(new JsonObject { ["urlPattern"] = "*" }) });
            await edge.SendAsync("Page.enable");
            await edge.SendAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = WriteGuard });
            await edge.SendAsync("Emulation.setDeviceMetricsOverride", new JsonObject
            {
                ["width"] = width, ["height"] = height, ["deviceScaleFactor"] = 1, ["mobile"] = false,
            });
            return edge;
        }
        catch
        {
            await edge.DisposeAsync();
            throw;
        }
    }

    private async Task ConnectAsync()
    {
        var portFile = Path.Combine(_profile, "DevToolsActivePort");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        string? port = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(portFile) && File.ReadAllLines(portFile) is [var first, ..] && first.Length > 0)
                {
                    port = first.Trim();
                    break;
                }
            }
            catch (IOException)
            {
            }
            await Task.Delay(100);
        }
        if (port is null)
            throw new TimeoutException("Edge wrote no DevToolsActivePort.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string? socketUrl = null;
        while (socketUrl is null && DateTime.UtcNow < deadline)
        {
            var list = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"))!.AsArray();
            socketUrl = list.FirstOrDefault(t => (string?)t?["type"] == "page")?["webSocketDebuggerUrl"]?.GetValue<string>();
            if (socketUrl is null)
                await Task.Delay(100);
        }
        if (socketUrl is null)
            throw new TimeoutException("Edge has no page target.");
        var uri = new Uri(socketUrl);
        if (!uri.IsLoopback)
            throw new InvalidOperationException("DevTools endpoint is not loopback: " + uri.Host);
        await _socket.ConnectAsync(uri, CancellationToken.None);
        _receiver = Task.Run(ReceiveLoop);
    }

    public async Task<JsonElement> SendAsync(string method, JsonObject? parameters = null, int timeoutSeconds = 30)
    {
        if (method.StartsWith("Input.", StringComparison.Ordinal))
            throw new InvalidOperationException("The layout tests never send input events.");
        if (_closed is { } closed)
            throw new InvalidOperationException("The DevTools connection is closed (Edge exited or crashed).", closed);
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        try
        {
            // The receive loop may have ended (and failed the waiting calls) between the check above and the add.
            if (_closed is { } late)
                throw new InvalidOperationException("The DevTools connection is closed (Edge exited or crashed).", late);
            await SendRawAsync(message);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            return await tcs.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"{method} did not answer in {timeoutSeconds} s.");
        }
    }

    // ClientWebSocket allows one send at a time; calls from tests and the request guard share the socket.
    private async Task SendRawAsync(JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await _sendLock.WaitAsync();
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private bool RequestAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is "file" or "data" or "about" or "blob")
            return true;
        return _allowedOrigin is not null
               && uri.Port != ForbiddenPort
               && string.Equals(uri.Scheme, _allowedOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(uri.Host, _allowedOrigin.Host, StringComparison.OrdinalIgnoreCase)
               && uri.Port == _allowedOrigin.Port;
    }

    private async Task OnRequestPausedAsync(JsonElement parameters)
    {
        var requestId = parameters.GetProperty("requestId").GetString()!;
        var url = parameters.GetProperty("request").GetProperty("url").GetString() ?? "";
        JsonObject reply;
        if (RequestAllowed(url))
        {
            reply = new JsonObject { ["method"] = "Fetch.continueRequest", ["params"] = new JsonObject { ["requestId"] = requestId } };
        }
        else
        {
            _blockedRequests.Enqueue(url);
            reply = new JsonObject
            {
                ["method"] = "Fetch.failRequest",
                ["params"] = new JsonObject { ["requestId"] = requestId, ["errorReason"] = "BlockedByClient" },
            };
        }
        reply["id"] = Interlocked.Increment(ref _nextId);   // the answer is not awaited
        try
        {
            await SendRawAsync(reply);
        }
        catch (Exception) when (_closed is not null || _stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>Evaluates an expression and returns its value (by value).</summary>
    public async Task<JsonElement> EvaluateAsync(string expression)
    {
        var result = await SendAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true,
        });
        if (result.TryGetProperty("exceptionDetails", out var error))
            throw new InvalidOperationException("Page script failed: " + error.GetRawText());
        return result.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
    }

    public async Task NavigateAsync(string url, int settleMs = 500)
    {
        var navigation = await SendAsync("Page.navigate", new JsonObject { ["url"] = url });
        if (navigation.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } text)
            throw new InvalidOperationException($"Navigation to {url} failed: {text}");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if ((await EvaluateAsync("document.readyState")).GetString() == "complete")
                break;
            await Task.Delay(100);
        }
        await Task.Delay(settleMs);
    }

    public async Task<byte[]> ScreenshotAsync()
    {
        var result = await SendAsync("Page.captureScreenshot", new JsonObject { ["format"] = "png" });
        return Convert.FromBase64String(result.GetProperty("data").GetString()!);
    }

    private async Task ReceiveLoop()
    {
        var buffer = new byte[1 << 16];
        using var message = new MemoryStream();
        try
        {
            while (!_stop.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var read = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (read.MessageType == WebSocketMessageType.Close)
                    break;
                message.Write(buffer, 0, read.Count);
                if (!read.EndOfMessage)
                    continue;
                using (var doc = JsonDocument.Parse(message.ToArray()))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var id) && id.TryGetInt32(out var number) && _pending.TryRemove(number, out var tcs))
                    {
                        if (root.TryGetProperty("error", out var error))
                            tcs.TrySetException(new InvalidOperationException(error.GetRawText()));
                        else if (root.TryGetProperty("result", out var result))
                            tcs.TrySetResult(result.Clone());
                        else
                            tcs.TrySetException(new InvalidOperationException("DevTools answer without result: " + root.GetRawText()));
                    }
                    else if (root.TryGetProperty("method", out var method) && method.GetString() == "Fetch.requestPaused"
                             && root.TryGetProperty("params", out var parameters))
                    {
                        _ = OnRequestPausedAsync(parameters.Clone());
                    }
                }
                message.SetLength(0);
            }
            _closed ??= new WebSocketException("Edge closed the DevTools connection.");
        }
        catch (Exception e)
        {
            _closed ??= e;
        }
        finally
        {
            // Edge exited or crashed: fail every waiting call now instead of letting each run into its timeout.
            _closed ??= new WebSocketException("DevTools connection ended.");
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var tcs))
                    tcs.TrySetException(new InvalidOperationException("The DevTools connection closed before Edge answered.", _closed));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }
        if (_receiver is not null)
            await Task.WhenAny(_receiver, Task.Delay(2000));
        _socket.Dispose();

        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }
        KillLeftovers(_profile);
        _process.Dispose();
        _stop.Dispose();

        for (var i = 0; i < 20 && Directory.Exists(_profile); i++)
        {
            try
            {
                Directory.Delete(_profile, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250);
            }
        }
    }

    // Only msedge.exe processes whose command line names this test's own profile folder.
    private static void KillLeftovers(string profile)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe'");
            foreach (var item in searcher.Get())
            {
                using (item)
                {
                    if (item["CommandLine"] is string commandLine
                        && commandLine.Contains(profile, StringComparison.OrdinalIgnoreCase)
                        && item["ProcessId"] is uint pid)
                    {
                        try
                        {
                            using var leftover = Process.GetProcessById((int)pid);
                            leftover.Kill();
                        }
                        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                        }
                    }
                }
            }
        }
        catch (System.Management.ManagementException)
        {
        }
    }
}
