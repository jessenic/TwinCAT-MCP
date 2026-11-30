using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>
/// One headless browser tab used for HMI previews, attached as a flat CDP session. It records what a render needs
/// to be judged by (console output and uncaught errors, failed and blocked requests, WebSocket frames) from the
/// start of each navigation, and it enforces the loopback network rule with CDP Fetch for its whole life.
/// </summary>
/// <remarks>
/// <para>Get a page through <see cref="HmiPreviewBrowser.AcquirePageAsync"/>: the lease serializes callers, so a
/// page is driven by one tool call at a time, and the browser keeps it warm between calls.</para>
/// <para>There is deliberately no API for input (no <c>Input.*</c>): the preview looks at pages and never operates
/// them. The members that take JavaScript are internal and exist for tools that run fixed templates.</para>
/// </remarks>
public sealed class HmiPreviewPage
{
    /// <summary>
    /// Longest side, in image pixels, of a full-page or clipped capture. A page can be any size; an unbounded capture
    /// of a 5000x60000 document is a 300-megapixel image that costs seconds and hundreds of MB for nothing an agent
    /// can read. Larger areas are cut at the bottom and right.
    /// </summary>
    public const int MaxCaptureSide = 16384;

    /// <summary>Most image pixels in one capture (width times height); taller areas are cut at the bottom.</summary>
    public const long MaxCapturePixels = 50_000_000;

    /// <summary>Longest console, log or exception text kept per entry.</summary>
    internal const int MaxMessageChars = 8000;

    private readonly CdpConnection _connection;
    private readonly HmiPreviewBrowserOptions _options;
    private readonly object _lock = new();
    private readonly List<PreviewConsoleMessage> _console = [];
    private readonly List<PreviewFailedRequest> _failed = [];
    private readonly List<PreviewBlockedRequest> _blocked = [];
    private readonly List<PreviewWebSocketFrame> _frames = [];
    private readonly Dictionary<string, (string Url, string? Type)> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _webSockets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blockedNetworkIds = new(StringComparer.Ordinal);
    private readonly List<string> _initScriptIds = [];
    private readonly IDisposable _subscription;
    private int _droppedConsole;
    private int _droppedFrames;
    private int _droppedRequests;
    private volatile string? _brokenReason;

    private HmiPreviewPage(CdpConnection connection, string targetId, string sessionId, string origin, HmiPreviewBrowserOptions options)
    {
        _connection = connection;
        _options = options;
        TargetId = targetId;
        SessionId = sessionId;
        Origin = origin;
        _subscription = connection.Subscribe(null, sessionId, OnEvent);
    }

    /// <summary>The CDP target id of the tab.</summary>
    public string TargetId { get; }

    /// <summary>The flat CDP session the page is driven through.</summary>
    public string SessionId { get; }

    /// <summary>The server origin this page is pooled for (<c>http://127.0.0.1:3004</c>).</summary>
    public string Origin { get; }

    /// <summary>The viewport last applied with <see cref="SetViewportAsync"/>.</summary>
    public PreviewViewport Viewport { get; private set; }

    /// <summary>URL of the last successful <see cref="NavigateAsync"/>.</summary>
    public string? Url { get; private set; }

    /// <summary>Why the page cannot be used any more (crashed, closed, browser gone), or null while it is fine.</summary>
    public string? BrokenReason => _brokenReason ?? (_connection.IsClosed ? "the browser connection closed" : null);

    /// <summary>True when the page crashed, was closed or lost its browser; the pool replaces it.</summary>
    public bool IsBroken => BrokenReason is not null;

    /// <summary>Console calls, uncaught exceptions and browser log entries since the last navigation.</summary>
    public IReadOnlyList<PreviewConsoleMessage> ConsoleMessages { get { lock (_lock) return _console.ToArray(); } }

    /// <summary>Uncaught exceptions only (the "exception" entries of <see cref="ConsoleMessages"/>).</summary>
    public IReadOnlyList<PreviewConsoleMessage> PageErrors { get { lock (_lock) return _console.Where(m => m.Source == "exception").ToArray(); } }

    /// <summary>Requests that failed or answered 400 or more since the last navigation (blocked ones excluded).</summary>
    public IReadOnlyList<PreviewFailedRequest> FailedRequests { get { lock (_lock) return _failed.ToArray(); } }

    /// <summary>Requests refused by the loopback rule since the last navigation.</summary>
    public IReadOnlyList<PreviewBlockedRequest> BlockedRequests { get { lock (_lock) return _blocked.ToArray(); } }

    /// <summary>WebSocket frames sent and received since the last navigation, oldest first, capped.</summary>
    public IReadOnlyList<PreviewWebSocketFrame> WebSocketFrames { get { lock (_lock) return _frames.ToArray(); } }

    /// <summary>How many console messages, frames and failed or blocked requests the caps left out since navigation.</summary>
    public (int Console, int Frames, int Requests) Dropped
    {
        get { lock (_lock) return (_droppedConsole, _droppedFrames, _droppedRequests); }
    }

    internal static async Task<HmiPreviewPage> CreateAsync(
        CdpConnection connection, string origin, PreviewViewport viewport, HmiPreviewBrowserOptions options, CancellationToken cancellationToken)
    {
        // Each page gets its own window. Tabs of one window hide each other, and a hidden tab produces no new frames:
        // a full-page capture of a page that is not the front tab never answers, and a plain one can show an old frame.
        var created = await connection.SendAsync("Target.createTarget", new { url = "about:blank", newWindow = true }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var targetId = created.GetProperty("targetId").GetString()!;
        try
        {
            var sessionId = await connection.AttachToTargetAsync(targetId, cancellationToken).ConfigureAwait(false);
            var page = new HmiPreviewPage(connection, targetId, sessionId, origin, options);
            await page.InitializeAsync(viewport, cancellationToken).ConfigureAwait(false);
            return page;
        }
        catch
        {
            await CloseTargetAsync(connection, targetId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(PreviewViewport viewport, CancellationToken cancellationToken)
    {
        // Fetch first: from here on every request of this tab passes the loopback rule before it leaves the browser.
        await SendAsync("Fetch.enable", new
        {
            patterns = new[] { new { urlPattern = "*", requestStage = "Request" } },
            handleAuthRequests = false,
        }, cancellationToken).ConfigureAwait(false);
        // Inspector.targetCrashed is only sent once the domain is enabled.
        await SendAsync("Inspector.enable", null, cancellationToken).ConfigureAwait(false);
        await SendAsync("Page.enable", null, cancellationToken).ConfigureAwait(false);
        await SendAsync("Runtime.enable", null, cancellationToken).ConfigureAwait(false);
        await SendAsync("Log.enable", null, cancellationToken).ConfigureAwait(false);
        await SendAsync("Network.enable", new { maxTotalBufferSize = 0, maxResourceBufferSize = 0 }, cancellationToken).ConfigureAwait(false);
        await SetViewportAsync(viewport.Width, viewport.Height, viewport.DeviceScale, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the page's viewport (CSS pixels) and device scale with <c>Emulation.setDeviceMetricsOverride</c>, so a
    /// screenshot of the viewport is exactly <c>width*deviceScale</c> by <c>height*deviceScale</c> pixels.
    /// </summary>
    public async Task SetViewportAsync(int width, int height, double deviceScale = 1, CancellationToken cancellationToken = default)
    {
        var viewport = new PreviewViewport(width, height, deviceScale);
        viewport.Validate();
        await SendAsync("Emulation.setDeviceMetricsOverride", new
        {
            width,
            height,
            deviceScaleFactor = deviceScale,
            mobile = false,
            screenWidth = width,
            screenHeight = height,
        }, cancellationToken).ConfigureAwait(false);
        Viewport = viewport;
    }

    /// <summary>
    /// Registers <paramref name="source"/> to run in every new document of this page before the page's own scripts
    /// (<c>Page.addScriptToEvaluateOnNewDocument</c>); add it before <see cref="NavigateAsync"/>. Used to install
    /// the preview write guard. Scripts are cleared when the page is next leased.
    /// </summary>
    internal async Task<string> AddInitScriptAsync(string source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = await SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source }, cancellationToken).ConfigureAwait(false);
        var id = result.GetProperty("identifier").GetString()!;
        lock (_lock)
            _initScriptIds.Add(id);
        return id;
    }

    /// <summary>Removes every script added with <see cref="AddInitScriptAsync"/>.</summary>
    internal async Task ClearInitScriptsAsync(CancellationToken cancellationToken = default)
    {
        string[] ids;
        lock (_lock)
        {
            ids = _initScriptIds.ToArray();
            _initScriptIds.Clear();
        }
        foreach (var id in ids)
            await SendAsync("Page.removeScriptToEvaluateOnNewDocument", new { identifier = id }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Turns the browser cache off (or back on) for this page, for a render that must not reuse old files.</summary>
    public Task SetCacheDisabledAsync(bool disabled, CancellationToken cancellationToken = default)
        => SendAsync("Network.setCacheDisabled", new { cacheDisabled = disabled }, cancellationToken);

    /// <summary>
    /// Navigates to <paramref name="url"/> (http or https on a loopback host, on this page's origin) and waits for
    /// the load event. The console, request and frame records start empty for the new document. Throws
    /// <see cref="CdpException"/> when the browser reports a navigation error and <see cref="TimeoutException"/>
    /// when the page does not load in time.
    /// </summary>
    public async Task<PreviewNavigation> NavigateAsync(string url, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var origin = PreviewNetworkPolicy.GetPageOrigin(url);
        if (!string.Equals(origin, Origin, StringComparison.Ordinal))
            throw new ArgumentException($"This preview page serves {Origin}; '{url}' needs a page for {origin}.", nameof(url));
        ThrowIfBroken();

        ResetRecords();
        var stopwatch = Stopwatch.StartNew();
        using var navigationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loaded = _connection.WaitForEventAsync("Page.loadEventFired", SessionId, timeout, cancellationToken: navigationCts.Token);
        try
        {
            var result = await SendAsync("Page.navigate", new { url }, cancellationToken, timeout).ConfigureAwait(false);
            if (result.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } errorText)
                throw new CdpException($"Navigation to {url} failed: {errorText}");
            var loaderId = result.TryGetProperty("loaderId", out var l) ? l.GetString() : null;
            if (loaderId is null)
            {
                // A same-document navigation (only the #fragment changed) fires no load event.
                Url = url;
                return new PreviewNavigation(url, null, stopwatch.Elapsed);
            }

            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"{url} did not load within {timeout.TotalSeconds:0.#} s.");
            try
            {
                await loaded.ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{url} did not finish loading within {timeout.TotalSeconds:0.#} s.", ex);
            }
            Url = url;
            return new PreviewNavigation(url, loaderId, stopwatch.Elapsed);
        }
        finally
        {
            navigationCts.Cancel();
            // The wait task is abandoned on error paths; observe it so it never surfaces as unobserved.
            _ = loaded.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Polls <paramref name="expression"/> until its value is neither false, null nor undefined and has stayed the
    /// same for <paramref name="stableFor"/>, or <paramref name="timeout"/> passes. Errors while evaluating (the
    /// framework not loaded yet) count as not ready. Example: TcHmi's WebSocket is ready and the number of
    /// <c>[data-tchmi-type]</c> elements has stopped changing.
    /// </summary>
    internal async Task<PreviewWaitResult> WaitForAsync(
        string expression,
        TimeSpan stableFor,
        TimeSpan timeout,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default)
    {
        var poll = pollInterval ?? TimeSpan.FromMilliseconds(100);
        var stopwatch = Stopwatch.StartNew();
        string? stableRaw = null;
        var stableSince = TimeSpan.Zero;
        var polls = 0;
        while (true)
        {
            ThrowIfBroken();
            JsonElement value = default;
            string? raw = null;
            polls++;
            try
            {
                var evalTimeout = timeout - stopwatch.Elapsed;
                if (evalTimeout < TimeSpan.FromSeconds(1))
                    evalTimeout = TimeSpan.FromSeconds(1);
                var result = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true }, cancellationToken, evalTimeout).ConfigureAwait(false);
                if (!result.TryGetProperty("exceptionDetails", out _) && result.TryGetProperty("result", out var remote)
                    && remote.TryGetProperty("value", out var v))
                {
                    value = v;
                    raw = v.GetRawText();
                }
            }
            catch (CdpException ex) when (ex is not CdpConnectionClosedException)
            {
                // "Execution context was destroyed" and similar while the page is still loading.
            }
            catch (TimeoutException)
            {
            }

            var ready = raw is not null and not "false" and not "null";
            var now = stopwatch.Elapsed;
            if (ready && raw == stableRaw)
            {
                if (now - stableSince >= stableFor)
                    return new PreviewWaitResult(true, value, now, polls);
            }
            else
            {
                stableRaw = ready ? raw : null;
                stableSince = now;
                if (ready && stableFor <= TimeSpan.Zero)
                    return new PreviewWaitResult(true, value, now, polls);
            }
            if (now >= timeout)
                return new PreviewWaitResult(false, value, now, polls);
            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Evaluates <paramref name="expression"/> in the page and returns its value as JSON (Undefined for undefined).
    /// Internal on purpose: tools build expressions from fixed templates with validated names; no caller-supplied
    /// JavaScript may reach this. Throws <see cref="PreviewScriptException"/> when the expression throws.
    /// </summary>
    internal async Task<JsonElement> EvaluateAsync(string expression, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true }, cancellationToken, timeout).ConfigureAwait(false);
        if (result.TryGetProperty("exceptionDetails", out var details))
            throw new PreviewScriptException(DescribeException(details));
        return result.TryGetProperty("result", out var remote) && remote.TryGetProperty("value", out var value) ? value : default;
    }

    /// <summary>
    /// Captures a PNG: the viewport, the <paramref name="clip"/> rectangle (CSS pixels of the page), or with
    /// <paramref name="fullPage"/> the whole document beyond the viewport. Pixel size is CSS size times device scale.
    /// Full-page and clipped areas are cut to <see cref="MaxCaptureSide"/> and <see cref="MaxCapturePixels"/>; compare
    /// the PNG size with the request to tell.
    /// </summary>
    public async Task<byte[]> CaptureScreenshotAsync(
        PreviewRect? clip = null,
        bool fullPage = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        object parameters;
        if (fullPage && clip is null)
        {
            var metrics = await SendAsync("Page.getLayoutMetrics", null, cancellationToken).ConfigureAwait(false);
            var size = metrics.TryGetProperty("cssContentSize", out var css) ? css : metrics.GetProperty("contentSize");
            var (width, height) = LimitCaptureSize(
                Math.Max(Viewport.Width, Math.Ceiling(size.GetProperty("width").GetDouble())),
                Math.Max(Viewport.Height, Math.Ceiling(size.GetProperty("height").GetDouble())));
            parameters = new
            {
                format = "png",
                captureBeyondViewport = true,
                clip = new { x = 0, y = 0, width, height, scale = 1 },
            };
        }
        else if (clip is { } rect)
        {
            if (!(rect.Width > 0 && rect.Height > 0) || !double.IsFinite(rect.X) || !double.IsFinite(rect.Y)
                || !double.IsFinite(rect.Width) || !double.IsFinite(rect.Height))
                throw new ArgumentOutOfRangeException(nameof(clip), "A clip needs a finite position and a positive width and height.");
            var (width, height) = LimitCaptureSize(rect.Width, rect.Height);
            parameters = new
            {
                format = "png",
                captureBeyondViewport = fullPage,
                clip = new { x = rect.X, y = rect.Y, width, height, scale = 1 },
            };
        }
        else
        {
            parameters = new { format = "png" };
        }
        var result = await SendAsync("Page.captureScreenshot", parameters, cancellationToken, timeout ?? TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        return Convert.FromBase64String(result.GetProperty("data").GetString()!);
    }

    /// <summary>Cuts a CSS-pixel capture area so the image stays within <see cref="MaxCaptureSide"/> and <see cref="MaxCapturePixels"/>.</summary>
    private (double Width, double Height) LimitCaptureSize(double cssWidth, double cssHeight)
    {
        var scale = Viewport.DeviceScale > 0 ? Viewport.DeviceScale : 1;
        var maxSide = Math.Floor(MaxCaptureSide / scale);
        var width = Math.Min(cssWidth, maxSide);
        var height = Math.Min(cssHeight, maxSide);
        var maxHeightForArea = Math.Floor(MaxCapturePixels / (width * scale * scale));
        return (width, Math.Max(1, Math.Min(height, maxHeightForArea)));
    }

    internal async Task PrepareForLeaseAsync(PreviewViewport viewport, CancellationToken cancellationToken)
    {
        ThrowIfBroken();
        await ClearInitScriptsAsync(cancellationToken).ConfigureAwait(false);
        if (Viewport != viewport)
            await SetViewportAsync(viewport.Width, viewport.Height, viewport.DeviceScale, cancellationToken).ConfigureAwait(false);
    }

    internal void MarkBroken(string reason) => _brokenReason ??= reason;

    internal async Task CloseAsync()
    {
        MarkBroken("the page was closed");
        _subscription.Dispose();
        await CloseTargetAsync(_connection, TargetId).ConfigureAwait(false);
    }

    private static async Task CloseTargetAsync(CdpConnection connection, string targetId)
    {
        if (connection.IsClosed)
            return;
        try
        {
            await connection.SendAsync("Target.closeTarget", new { targetId }, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException)
        {
            // Already gone, or the browser is going down with it.
        }
    }

    private Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken cancellationToken, TimeSpan? timeout = null)
        => _connection.SendAsync(method, parameters, SessionId, timeout, cancellationToken);

    private void ThrowIfBroken()
    {
        if (BrokenReason is { } reason)
            throw new CdpConnectionClosedException($"The preview page cannot be used: {reason}.");
    }

    private void ResetRecords()
    {
        lock (_lock)
        {
            _console.Clear();
            _failed.Clear();
            _blocked.Clear();
            _frames.Clear();
            _requests.Clear();
            _webSockets.Clear();
            _blockedNetworkIds.Clear();
            _droppedConsole = _droppedFrames = _droppedRequests = 0;
        }
    }

    // ---- events (run on the CDP receive loop: record and return, never wait) ----

    private void OnEvent(CdpEvent e)
    {
        var p = e.Params;
        switch (e.Method)
        {
            case "Fetch.requestPaused":
                OnRequestPaused(p);
                break;
            case "Network.requestWillBeSent":
                lock (_lock)
                {
                    if (_requests.Count < 10_000)
                        _requests[Str(p, "requestId") ?? ""] = (Str(p.GetProperty("request"), "url") ?? "", Str(p, "type"));
                }
                break;
            case "Network.responseReceived":
                if (p.TryGetProperty("response", out var response)
                    && response.TryGetProperty("status", out var s) && s.TryGetInt32(out var status) && status >= 400)
                {
                    AddFailed(new PreviewFailedRequest(Str(response, "url") ?? "", status, Str(response, "statusText"), Str(p, "type"), DateTimeOffset.Now));
                }
                break;
            case "Network.loadingFailed":
                OnLoadingFailed(p);
                break;
            case "Network.webSocketCreated":
                OnWebSocketCreated(p);
                break;
            case "Network.webSocketFrameSent":
                OnWebSocketFrame(p, sent: true);
                break;
            case "Network.webSocketFrameReceived":
                OnWebSocketFrame(p, sent: false);
                break;
            case "Runtime.consoleAPICalled":
                AddConsole(new PreviewConsoleMessage(
                    "console",
                    Str(p, "type") ?? "log",
                    FormatConsoleArgs(p),
                    TopFrame(p, out var line),
                    line,
                    DateTimeOffset.Now));
                break;
            case "Runtime.exceptionThrown":
                if (p.TryGetProperty("exceptionDetails", out var details))
                {
                    AddConsole(new PreviewConsoleMessage(
                        "exception",
                        "error",
                        DescribeException(details),
                        Str(details, "url"),
                        details.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var lineNumber) ? lineNumber + 1 : null,
                        DateTimeOffset.Now));
                }
                break;
            case "Log.entryAdded":
                if (p.TryGetProperty("entry", out var entry))
                {
                    AddConsole(new PreviewConsoleMessage(
                        Str(entry, "source") ?? "other",
                        Str(entry, "level") ?? "info",
                        Str(entry, "text") ?? "",
                        Str(entry, "url"),
                        entry.TryGetProperty("lineNumber", out var eln) && eln.TryGetInt32(out var entryLine) ? entryLine + 1 : null,
                        DateTimeOffset.Now));
                }
                break;
            case "Page.javascriptDialogOpening":
                OnDialog(p);
                break;
            case "Inspector.targetCrashed":
                MarkBroken("the page crashed");
                break;
            case "Inspector.detached":
                MarkBroken($"the DevTools session detached ({Str(p, "reason")})");
                break;
        }
    }

    /// <summary>
    /// alert, confirm, prompt and beforeunload stop the page's JavaScript until answered, so the load event, every
    /// evaluation and the wait would hang. Each is answered at once and recorded with source "dialog": confirm and
    /// prompt are cancelled (the preview never agrees to anything on an operator's behalf), beforeunload is allowed
    /// so the next navigation is not held back.
    /// </summary>
    private void OnDialog(JsonElement p)
    {
        var type = Str(p, "type") ?? "alert";
        AddConsole(new PreviewConsoleMessage("dialog", type, Str(p, "message") ?? "", Str(p, "url"), null, DateTimeOffset.Now));
        FireAndForget("Page.handleJavaScriptDialog", new { accept = type == "beforeunload" });
    }

    private void OnRequestPaused(JsonElement p)
    {
        var requestId = Str(p, "requestId");
        if (requestId is null)
            return;
        var url = p.TryGetProperty("request", out var request) ? Str(request, "url") : null;
        var reason = PreviewNetworkPolicy.Check(url);
        if (reason is null)
        {
            FireAndForget("Fetch.continueRequest", new { requestId });
            return;
        }

        lock (_lock)
        {
            if (Str(p, "networkId") is { } networkId)
                _blockedNetworkIds.Add(networkId);
            if (_blocked.Count < _options.MaxRecordedRequests)
                _blocked.Add(new PreviewBlockedRequest(url ?? "", Str(p, "resourceType"), reason, DateTimeOffset.Now));
            else
                _droppedRequests++;
        }
        FireAndForget("Fetch.failRequest", new { requestId, errorReason = "BlockedByClient" });
    }

    private void OnLoadingFailed(JsonElement p)
    {
        var requestId = Str(p, "requestId") ?? "";
        if (p.TryGetProperty("canceled", out var canceled) && canceled.ValueKind == JsonValueKind.True)
            return;
        string url;
        string? type;
        lock (_lock)
        {
            if (_blockedNetworkIds.Contains(requestId))
                return;
            (url, type) = _requests.TryGetValue(requestId, out var known) ? known : ("", Str(p, "type"));
        }
        var errorText = Str(p, "errorText");
        // A blocked request whose Fetch event carried no networkId still shows up here; it is already in Blocked.
        if (errorText == "net::ERR_BLOCKED_BY_CLIENT" && !PreviewNetworkPolicy.IsAllowed(url))
            return;
        AddFailed(new PreviewFailedRequest(url, null, errorText, type ?? Str(p, "type"), DateTimeOffset.Now));
    }

    private void OnWebSocketCreated(JsonElement p)
    {
        var url = Str(p, "url") ?? "";
        lock (_lock)
        {
            if (_webSockets.Count < 1000)
                _webSockets[Str(p, "requestId") ?? ""] = url;
        }
        // Fetch does not see WebSocket handshakes. The browser's dead proxy refuses non-loopback sockets
        // (see HmiPreviewBrowser); record them here so the refusal is visible.
        if (PreviewNetworkPolicy.Check(url) is { } reason)
        {
            lock (_lock)
            {
                if (_blocked.Count < _options.MaxRecordedRequests)
                    _blocked.Add(new PreviewBlockedRequest(url, "WebSocket", reason, DateTimeOffset.Now));
                else
                    _droppedRequests++;
            }
        }
    }

    private void OnWebSocketFrame(JsonElement p, bool sent)
    {
        if (!p.TryGetProperty("response", out var response))
            return;
        var payload = Str(response, "payloadData") ?? "";
        var truncated = payload.Length > _options.MaxFramePayloadChars;
        if (truncated)
            payload = Cut(payload, _options.MaxFramePayloadChars);
        var opcode = response.TryGetProperty("opcode", out var o) && o.TryGetInt32(out var op) ? op : 1;
        lock (_lock)
        {
            if (_frames.Count >= _options.MaxWebSocketFrames)
            {
                _droppedFrames++;
                return;
            }
            var url = _webSockets.TryGetValue(Str(p, "requestId") ?? "", out var u) ? u : null;
            _frames.Add(new PreviewWebSocketFrame(url, sent, opcode, payload, truncated, DateTimeOffset.Now));
        }
    }

    private void AddConsole(PreviewConsoleMessage message)
    {
        lock (_lock)
        {
            if (_console.Count < _options.MaxConsoleMessages)
                _console.Add(message.Text.Length > MaxMessageChars ? message with { Text = Cut(message.Text, MaxMessageChars) + "…" } : message);
            else
                _droppedConsole++;
        }
    }

    private void AddFailed(PreviewFailedRequest failed)
    {
        lock (_lock)
        {
            if (_failed.Count < _options.MaxRecordedRequests)
                _failed.Add(failed);
            else
                _droppedRequests++;
        }
    }

    private void FireAndForget(string method, object parameters)
    {
        var task = _connection.SendAsync(method, parameters, SessionId, TimeSpan.FromSeconds(10));
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private static string? Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? TopFrame(JsonElement p, out int? line)
    {
        line = null;
        if (p.TryGetProperty("stackTrace", out var stack) && stack.TryGetProperty("callFrames", out var frames)
            && frames.ValueKind == JsonValueKind.Array && frames.GetArrayLength() > 0)
        {
            var top = frames[0];
            if (top.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var n))
                line = n + 1;
            return Str(top, "url");
        }
        return null;
    }

    private static string FormatConsoleArgs(JsonElement p)
    {
        if (!p.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array)
            return "";
        var text = new StringBuilder();
        foreach (var arg in args.EnumerateArray())
        {
            if (text.Length > 0)
                text.Append(' ');
            text.Append(FormatRemoteObject(arg));
            if (text.Length > 4000)
                return Cut(text.ToString(), 4000) + "…";
        }
        return text.ToString();
    }

    /// <summary>
    /// The first <paramref name="max"/> UTF-16 units of <paramref name="text"/>, one less when the cut would split a
    /// surrogate pair: a lone surrogate is not valid Unicode and breaks strict UTF-8 encoders down the line.
    /// </summary>
    internal static string Cut(string text, int max)
    {
        if (text.Length <= max)
            return text;
        if (max <= 0)
            return "";
        return char.IsHighSurrogate(text[max - 1]) ? text[..(max - 1)] : text[..max];
    }

    private static string FormatRemoteObject(JsonElement arg)
    {
        if (arg.TryGetProperty("value", out var value))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "null",
                _ => value.GetRawText(),
            };
        }
        if (Str(arg, "unserializableValue") is { } unserializable)
            return unserializable;
        if (Str(arg, "description") is { } description)
            return description;
        return Str(arg, "type") ?? "";
    }

    private static string DescribeException(JsonElement details)
    {
        if (details.TryGetProperty("exception", out var exception) && Str(exception, "description") is { } description)
            return description;
        var text = Str(details, "text") ?? "Uncaught exception";
        if (details.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var line))
            text += string.Create(CultureInfo.InvariantCulture, $" (line {line + 1})");
        return text;
    }
}
