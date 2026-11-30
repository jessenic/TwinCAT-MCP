using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.Preview;

/// <summary>
/// Hostile cases for the CDP client without a browser: a fake loopback DevTools endpoint that sends garbage,
/// answers out of order, floods events, stops reading or dies.
/// </summary>
public sealed class CdpConnectionHostileTests
{
    [Fact]
    public async Task MalformedMessages_AreIgnored_AndTheConnectionKeepsWorking()
    {
        await using var server = new FakeCdpServer(async (ws, request) =>
        {
            await ws.SendText("this is not json");
            await ws.SendText("[1,2,3]");
            await ws.SendText("42");
            await ws.SendText("{\"id\":\"x\",\"result\":{}}");
            await ws.SendText("{\"id\":999999,\"result\":{}}");
            await ws.SendText("{\"method\":17}");
            await ws.SendText("{\"method\":\"Page.weird\",\"params\":\"not an object\"}");
            await ws.SendText("{\"id\":" + request.GetProperty("id").GetInt64() + ",\"result\":{\"ok\":\"éüß ✓ 😀\"}}");
        });
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var events = 0;
        using var _ = connection.Subscribe(null, null, e => { events++; throw new InvalidOperationException("faulty handler"); });

        var result = await connection.SendAsync("Test.one", timeout: TimeSpan.FromSeconds(5));
        Assert.Equal("éüß ✓ 😀", result.GetProperty("ok").GetString());
        Assert.False(connection.IsClosed);
        Assert.True(events >= 1);
    }

    [Fact]
    public async Task ErrorAnswer_BecomesCdpException_WithCode()
    {
        await using var server = new FakeCdpServer(async (ws, request) =>
            await ws.SendText("{\"id\":" + request.GetProperty("id").GetInt64() + ",\"error\":{\"code\":-32601,\"message\":\"'X.y' wasn't found\",\"data\":\"detail\"}}"));
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var ex = await Assert.ThrowsAsync<CdpException>(() => connection.SendAsync("X.y", timeout: TimeSpan.FromSeconds(5)));
        Assert.Equal(-32601, ex.Code);
        Assert.Contains("detail", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutOfOrderAnswers_ReachTheirCallers()
    {
        var held = new List<long>();
        await using var server = new FakeCdpServer(async (ws, request) =>
        {
            held.Add(request.GetProperty("id").GetInt64());
            if (held.Count < 3)
                return;
            foreach (var id in held.AsEnumerable().Reverse())
                await ws.SendText("{\"id\":" + id + ",\"result\":{\"id\":" + id + "}}");
        });
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var calls = Enumerable.Range(0, 3).Select(_ => connection.SendAsync("Test.x", timeout: TimeSpan.FromSeconds(5))).ToArray();
        var results = await Task.WhenAll(calls);
        Assert.Equal(3, results.Select(r => r.GetProperty("id").GetInt64()).Distinct().Count());
    }

    [Fact]
    public async Task EventFlood_IsDispatched_AndCommandsStillAnswer()
    {
        const int Flood = 20_000;
        await using var server = new FakeCdpServer(async (ws, request) =>
        {
            for (var i = 0; i < Flood; i++)
                await ws.SendText("{\"method\":\"Runtime.consoleAPICalled\",\"sessionId\":\"S\",\"params\":{\"type\":\"log\",\"args\":[{\"type\":\"number\",\"value\":" + i + "}]}}");
            await ws.SendText("{\"id\":" + request.GetProperty("id").GetInt64() + ",\"result\":{}}");
        });
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var count = 0;
        using var _ = connection.Subscribe("Runtime.consoleAPICalled", "S", e => Interlocked.Increment(ref count));
        using var other = connection.Subscribe("Runtime.consoleAPICalled", "other-session", e => throw new InvalidOperationException("wrong session"));
        await connection.SendAsync("Test.flood", timeout: TimeSpan.FromSeconds(30));
        Assert.Equal(Flood, Volatile.Read(ref count));
    }

    [Fact]
    public async Task ServerDeath_FailsEveryPendingCallAtOnce()
    {
        var received = 0;
        FakeCdpServer? serverRef = null;
        await using var server = new FakeCdpServer(async (ws, request) =>
        {
            if (Interlocked.Increment(ref received) == 3)
                ws.Abort();
            await Task.CompletedTask;
        });
        serverRef = server;
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var stopwatch = Stopwatch.StartNew();
        var calls = Enumerable.Range(0, 3).Select(_ => connection.SendAsync("Test.hang", timeout: TimeSpan.FromSeconds(60))).ToArray();
        foreach (var call in calls)
            await Assert.ThrowsAsync<CdpConnectionClosedException>(() => call);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed}");
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<CdpConnectionClosedException>(() => connection.SendAsync("Test.after"));
        await Assert.ThrowsAsync<CdpConnectionClosedException>(() => connection.WaitForEventAsync("X.y", null, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task SilentServer_TimesOut()
    {
        await using var server = new FakeCdpServer((ws, request) => Task.CompletedTask);
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => connection.SendAsync("Test.silent", timeout: TimeSpan.FromMilliseconds(300)));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(() => connection.WaitForEventAsync("X.never", null, TimeSpan.FromMilliseconds(200)));
        Assert.False(connection.IsClosed);
    }

    [Fact]
    public async Task ServerThatStopsReading_DoesNotHangASendPastItsTimeout()
    {
        // The fake server accepts the socket and then never reads: TCP buffers fill and a large send blocks.
        await using var server = new FakeCdpServer((ws, request) => Task.CompletedTask, readRequests: false);
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        var big = new string('x', 64 * 1024 * 1024);
        var stopwatch = Stopwatch.StartNew();
        var call = connection.SendAsync("Test.big", new { big }, timeout: TimeSpan.FromSeconds(2));
        var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.Same(call, finished);
        await Assert.ThrowsAnyAsync<Exception>(() => call);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"took {stopwatch.Elapsed}");
        // A later call must not queue behind the stuck send forever either.
        var later = connection.SendAsync("Test.later", timeout: TimeSpan.FromSeconds(1));
        Assert.Same(later, await Task.WhenAny(later, Task.Delay(TimeSpan.FromSeconds(10))));
        await Assert.ThrowsAnyAsync<Exception>(() => later);
    }

    [Fact]
    public async Task InputMethods_AreRefused_InAnyCase()
    {
        await using var server = new FakeCdpServer((ws, request) => Task.CompletedTask);
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        foreach (var method in new[] { "Input.dispatchKeyEvent", "input.dispatchMouseEvent", "INPUT.insertText", "Input.dispatchTouchEvent" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => connection.SendAsync(method));
        Assert.Empty(server.ReceivedMethods);
    }

    [Fact]
    public async Task Cancellation_LeavesNoPendingCall()
    {
        await using var server = new FakeCdpServer((ws, request) => Task.CompletedTask);
        await using var connection = await CdpConnection.ConnectAsync(server.Endpoint);
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.SendAsync("Test.cancel", cancellationToken: cts.Token));
        Assert.False(connection.IsClosed);
    }
}

/// <summary>Hostile pages against the real browser.</summary>
[Collection("HmiPreviewBrowser")]
public sealed class HmiPreviewHostilePageTests(PreviewBrowserFixture fixture)
{
    private static readonly TimeSpan Load = TimeSpan.FromSeconds(20);

    private string Url(string path) => fixture.Server.BaseUrl + path;

    [BrowserFact]
    public async Task Alert_DoesNotHangTheLoadOrLaterCalls()
    {
        fixture.Server.Map("/alert.html", """
            <!doctype html><html><head><script>
            alert('blocking alert');
            window.__confirmed = confirm('write to PLC?');
            window.__prompted = prompt('value?', 'x');
            </script></head><body>alert</body></html>
            """);
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/alert.html"), new PreviewViewport(400, 300));
        await lease.Page.NavigateAsync(Url("/alert.html"), TimeSpan.FromSeconds(8));
        // A confirm is answered "cancel": the preview never agrees to anything on the operator's behalf.
        Assert.False((await lease.Page.EvaluateAsync("window.__confirmed", TimeSpan.FromSeconds(5))).GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await lease.Page.EvaluateAsync("window.__prompted", TimeSpan.FromSeconds(5))).ValueKind);
        Assert.Contains(lease.Page.ConsoleMessages, m => m.Source == "dialog" && m.Text.Contains("blocking alert", StringComparison.Ordinal));
        Assert.Contains(lease.Page.ConsoleMessages, m => m.Source == "dialog" && m.Text.Contains("write to PLC?", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task UnicodeConsoleAndFrames_SurviveTruncationAndSerialization()
    {
        await using var browser = new HmiPreviewBrowser(new HmiPreviewBrowserOptions { MaxFramePayloadChars = 5 });
        fixture.Server.Map("/unicode.html", """
            <!doctype html><html><head><meta charset="utf-8"><script>
            console.log('Übergröße ✓ 😀 ' + 'é'.repeat(10) + '😀'.repeat(3000));
            var ws = new WebSocket('ws://' + location.host + '/ws');
            ws.onopen = function () { ws.send('ab😀😀😀'); };
            ws.onmessage = function (e) { window.__echo = e.data; };
            </script></head><body>ü</body></html>
            """);
        await using var lease = await browser.AcquirePageAsync(Url("/unicode.html"), new PreviewViewport(400, 300));
        var page = lease.Page;
        await page.NavigateAsync(Url("/unicode.html"), Load);
        await HmiPreviewBrowserTests.WaitUntilAsync(() => page.WebSocketFrames.Count(f => !f.Sent) >= 1);

        var log = Assert.Single(page.ConsoleMessages, m => m.Source == "console");
        Assert.StartsWith("Übergröße ✓ 😀 éééééééééé", log.Text, StringComparison.Ordinal);
        var frame = page.WebSocketFrames.First(f => f.Sent);
        Assert.True(frame.Truncated);
        AssertWellFormed(log.Text);
        AssertWellFormed(frame.Payload);
        // What a tool does with the records: serialize them strictly to UTF-8 JSON.
        var json = JsonSerializer.Serialize(new { page.ConsoleMessages, page.WebSocketFrames });
        Assert.DoesNotContain("\\uFFFD", json, StringComparison.OrdinalIgnoreCase);
        new UTF8Encoding(false, true).GetBytes(log.Text + frame.Payload);
    }

    [BrowserFact]
    public async Task ConsoleFlood_IsCapped_AndThePageStaysResponsive()
    {
        fixture.Server.Map("/flood.html", """
            <!doctype html><html><head><script>
            for (var i = 0; i < 20000; i++) console.log('line ' + i);
            window.__done = true;
            </script></head><body>flood</body></html>
            """);
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/flood.html"), new PreviewViewport(400, 300));
        var page = lease.Page;
        await page.NavigateAsync(Url("/flood.html"), TimeSpan.FromSeconds(30));
        await HmiPreviewBrowserTests.WaitUntilAsync(() => Task.FromResult(page.Dropped.Console + page.ConsoleMessages.Count >= 20000), 30);
        Assert.Equal(1000, page.ConsoleMessages.Count);
        Assert.Equal(19000, page.Dropped.Console);
        var stopwatch = Stopwatch.StartNew();
        Assert.True((await page.EvaluateAsync("window.__done", TimeSpan.FromSeconds(10))).GetBoolean());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [BrowserFact]
    public async Task HugePage_FullPageScreenshot_StaysWithinTheCap()
    {
        fixture.Server.Map("/huge.html", """
            <!doctype html><html><body style="margin:0"><div style="width:5000px;height:60000px;background:linear-gradient(#f00,#00f)"></div></body></html>
            """);
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/huge.html"), new PreviewViewport(400, 300));
        await lease.Page.NavigateAsync(Url("/huge.html"), Load);
        var png = await lease.Page.CaptureScreenshotAsync(fullPage: true, timeout: TimeSpan.FromSeconds(60));
        var (width, height) = HmiPreviewBrowserTests.PngSize(png);
        Assert.InRange(width, 400, HmiPreviewPage.MaxCaptureSide);
        Assert.InRange(height, 300, HmiPreviewPage.MaxCaptureSide);
        // The page is still fine afterwards.
        Assert.Equal((400, 300), HmiPreviewBrowserTests.PngSize(await lease.Page.CaptureScreenshotAsync()));
    }

    [BrowserFact]
    public async Task NeverEndingLoad_TimesOut_AndThePageIsReusable()
    {
        fixture.Server.MapSlow("/slow.js", TimeSpan.FromSeconds(30));
        fixture.Server.Map("/hang.html", """<!doctype html><html><head><script src="/slow.js"></script></head><body>hang</body></html>""");
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/hang.html"), new PreviewViewport(400, 300));
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => lease.Page.NavigateAsync(Url("/hang.html"), TimeSpan.FromSeconds(1.5)));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(6), $"took {stopwatch.Elapsed}");
        await lease.Page.NavigateAsync(Url("/plain.html"), Load);
        Assert.Equal((400, 300), HmiPreviewBrowserTests.PngSize(await lease.Page.CaptureScreenshotAsync()));
    }

    [BrowserFact]
    public async Task RedirectToAnotherHost_IsBlocked()
    {
        fixture.Server.MapRedirect("/redirect", "http://example.invalid/evil.js");
        fixture.Server.Map("/redir.html", """<!doctype html><html><head><script src="/redirect"></script></head><body>r</body></html>""");
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/redir.html"), new PreviewViewport(400, 300));
        await lease.Page.NavigateAsync(Url("/redir.html"), Load);
        await HmiPreviewBrowserTests.WaitUntilAsync(() => lease.Page.BlockedRequests.Any(b => b.Url == "http://example.invalid/evil.js"));
        await Assert.ThrowsAnyAsync<Exception>(() => lease.Page.NavigateAsync(Url("/redirect"), Load));
    }

    [BrowserFact]
    public async Task Download_IsDenied()
    {
        var name = "hmi-preview-test-" + Guid.NewGuid().ToString("N") + ".bin";
        fixture.Server.MapDownload("/download", name);
        fixture.Server.Map("/dl.html", "<!doctype html><html><body><a id=a href=\"/download\" download>x</a><script>document.getElementById('a').click();</script></body></html>");
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/dl.html"), new PreviewViewport(400, 300));
        await lease.Page.NavigateAsync(Url("/dl.html"), Load);
        try
        {
            await lease.Page.NavigateAsync(Url("/download"), TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is CdpException or TimeoutException)
        {
        }
        await Task.Delay(1500);
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Assert.False(File.Exists(Path.Combine(downloads, name)), "the preview must not save downloads");
        Assert.Contains(fixture.Browser.Connection!.SentMethods, m => m == "Browser.setDownloadBehavior");
    }

    [BrowserFact]
    public async Task ManyConcurrentCallers_OnOnePage_AreSerialized()
    {
        var viewport = new PreviewViewport(333, 222);
        var active = 0;
        var maxActive = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            await using var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport);
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            await lease.Page.NavigateAsync(Url("/plain.html") + "?n=" + i, Load);
            var n = (await lease.Page.EvaluateAsync("location.search")).GetString();
            Interlocked.Decrement(ref active);
            return n;
        }));
        Assert.Equal(1, maxActive);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => "?n=" + i), results);
    }

    [BrowserFact]
    public async Task CancelledAcquire_DoesNotPinThePage()
    {
        var viewport = new PreviewViewport(334, 222);
        var held = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport);
        using (var cts = new CancellationTokenSource(200))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport, cts.Token));
        await held.DisposeAsync();
        await held.DisposeAsync(); // twice is harmless
        await using var again = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(held.Page, again.Page);
    }

    [BrowserFact]
    public async Task CrashedPage_IsMarkedBroken_AndReplacedOnTheNextLease()
    {
        var viewport = new PreviewViewport(335, 222);
        HmiPreviewPage crashed;
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport))
        {
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
            crashed = lease.Page;
            try
            {
                await fixture.Browser.Connection!.SendAsync("Page.crash", sessionId: lease.Page.SessionId, timeout: TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) when (ex is CdpException or TimeoutException)
            {
                // Page.crash may never answer: the renderer is gone.
            }
            await HmiPreviewBrowserTests.WaitUntilAsync(() => lease.Page.IsBroken);
        }
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport))
        {
            Assert.NotSame(crashed, lease.Page);
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
            Assert.Equal((335, 222), HmiPreviewBrowserTests.PngSize(await lease.Page.CaptureScreenshotAsync()));
        }
    }

    [BrowserFact]
    public async Task WebRtc_GathersNoUdpCandidates()
    {
        // WebRTC sends UDP straight from the browser: neither CDP Fetch nor the proxy sees it.
        fixture.Server.Map("/rtc.html", """
            <!doctype html><html><head><script>
            window.__candidates = [];
            window.__done = false;
            try {
              var pc = new RTCPeerConnection({ iceServers: [{ urls: 'stun:198.51.100.7:3478' }] });
              pc.createDataChannel('x');
              pc.onicecandidate = function (e) { if (e.candidate) window.__candidates.push(e.candidate.candidate); else window.__done = true; };
              pc.onicegatheringstatechange = function () { if (pc.iceGatheringState === 'complete') window.__done = true; };
              pc.createOffer().then(function (o) { return pc.setLocalDescription(o); });
            } catch (e) { window.__done = true; }
            setTimeout(function () { window.__done = true; }, 4000);
            </script></head><body>rtc</body></html>
            """);
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/rtc.html"), new PreviewViewport(403, 303));
        await lease.Page.NavigateAsync(Url("/rtc.html"), Load);
        await HmiPreviewBrowserTests.WaitUntilAsync(async () => (await lease.Page.EvaluateAsync("window.__done")).GetBoolean());
        var candidates = (await lease.Page.EvaluateAsync("window.__candidates")).EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.DoesNotContain(candidates, c => c.Contains(" udp ", StringComparison.OrdinalIgnoreCase));
    }

    [BrowserFact]
    public async Task OlderPage_IsNotHiddenBehindANewerOne()
    {
        fixture.Server.Map("/huge-older.html", """
            <!doctype html><html><body style="margin:0"><div style="width:800px;height:5000px;background:#0a0"></div></body></html>
            """);
        var older = new PreviewViewport(401, 301);
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), older))
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
        // A newer page opens after it (before the fix, as the front tab of the same window).
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(402, 302)))
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);

        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/huge-older.html"), older))
        {
            await lease.Page.NavigateAsync(Url("/huge-older.html"), Load);
            Assert.Equal("visible", (await lease.Page.EvaluateAsync("document.visibilityState")).GetString());
            var png = await lease.Page.CaptureScreenshotAsync(fullPage: true, timeout: TimeSpan.FromSeconds(15));
            Assert.Equal((800, 5000), HmiPreviewBrowserTests.PngSize(png));
        }
    }

    [BrowserFact]
    public async Task FragmentOnlyNavigation_DoesNotWaitForALoadThatNeverComes()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(336, 222));
        await lease.Page.NavigateAsync(Url("/plain.html"), Load);
        var stopwatch = Stopwatch.StartNew();
        await lease.Page.NavigateAsync(Url("/plain.html#part"), TimeSpan.FromSeconds(5));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        Assert.Equal("#part", (await lease.Page.EvaluateAsync("location.hash")).GetString());
    }

    [Fact]
    public void Viewport_RejectsHostileSizes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(0, 100).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(100, 100_000).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(100, 100, double.NaN).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(100, 100, double.PositiveInfinity).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PreviewViewport(100, 100, -1).Validate());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static void AssertWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]), $"lone high surrogate at {i}");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]), $"lone low surrogate at {i}");
            }
        }
    }
}

/// <summary>Profile housekeeping must only ever touch folders the preview made.</summary>
[Collection("HmiPreviewBrowser")]
public sealed class HmiPreviewProfileSafetyTests(PreviewBrowserFixture fixture)
{
    [BrowserFact]
    public async Task StaleProfileCleanup_LeavesForeignFoldersAlone()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-edge-test-" + Guid.NewGuid().ToString("N"));
        // A dead pid (int.MaxValue never runs) with a name that is not one of ours, and one that is.
        var foreign = Path.Combine(root, "2147483646-notes");
        var foreignDeep = Path.Combine(root, "2147483646-1-1-backup");
        var stale = Path.Combine(root, "2147483646-1-1");
        Directory.CreateDirectory(foreign);
        Directory.CreateDirectory(foreignDeep);
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(foreign, "keep.txt"), "keep");
        try
        {
            await using var browser = new HmiPreviewBrowser(new HmiPreviewBrowserOptions { UserDataRoot = root });
            await using (var lease = await browser.AcquirePageAsync(fixture.Server.BaseUrl + "/plain.html", new PreviewViewport(300, 200)))
                await lease.Page.NavigateAsync(fixture.Server.BaseUrl + "/plain.html", TimeSpan.FromSeconds(20));
            Assert.True(File.Exists(Path.Combine(foreign, "keep.txt")));
            Assert.True(Directory.Exists(foreignDeep));
            Assert.False(Directory.Exists(stale));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>A loopback WebSocket that plays a DevTools endpoint, for CDP client tests.</summary>
internal sealed class FakeCdpServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<FakeSocket, JsonElement, Task> _onRequest;
    private readonly bool _readRequests;
    private readonly Task _loop;
    private readonly CancellationTokenSource _stop = new();

    public FakeCdpServer(Func<FakeSocket, JsonElement, Task> onRequest, bool readRequests = true)
    {
        _onRequest = onRequest;
        _readRequests = readRequests;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        Endpoint = new Uri($"ws://127.0.0.1:{port}/devtools/browser/fake");
        _loop = Task.Run(AcceptAsync);
    }

    public Uri Endpoint { get; }

    public System.Collections.Concurrent.ConcurrentQueue<string> ReceivedMethods { get; } = new();

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _listener.Close();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }
    }

    private async Task AcceptAsync()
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
            _ = Task.Run(async () =>
            {
                try
                {
                    var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                    var socket = new FakeSocket(ws);
                    if (!_readRequests)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        return;
                    }
                    var buffer = new byte[1024 * 1024];
                    while (ws.State == WebSocketState.Open)
                    {
                        using var message = new MemoryStream();
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(buffer, _stop.Token);
                            if (result.MessageType == WebSocketMessageType.Close)
                                return;
                            message.Write(buffer, 0, result.Count);
                        }
                        while (!result.EndOfMessage);
                        var request = JsonSerializer.Deserialize<JsonElement>(message.ToArray());
                        ReceivedMethods.Enqueue(request.GetProperty("method").GetString()!);
                        await _onRequest(socket, request);
                    }
                }
                catch
                {
                }
            });
        }
    }
}

internal sealed class FakeSocket(WebSocket ws)
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task SendText(string text)
    {
        await _lock.WaitAsync();
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Abort() => ws.Abort();
}
