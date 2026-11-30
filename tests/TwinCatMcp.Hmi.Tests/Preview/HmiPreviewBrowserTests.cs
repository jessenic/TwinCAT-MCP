using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.Preview;

/// <summary>One shared browser and test server for the page tests (a browser start is the slow part).</summary>
public sealed class PreviewBrowserFixture : IAsyncLifetime
{
    internal PreviewTestServer Server { get; private set; } = null!;

    public HmiPreviewBrowser Browser { get; } = new();

    public Task InitializeAsync()
    {
        Server = new PreviewTestServer();
        Server.Map("/plain.html", """
            <!doctype html><html><body style="margin:0;background:#2050a0">
            <div id="box" style="position:absolute;left:10px;top:20px;width:100px;height:50px;background:#f00"></div>
            </body></html>
            """);
        Server.Map("/order.html", """
            <!doctype html><html><head><script>
            window.__order = (window.__order || []); window.__order.push('page');
            </script></head><body>order</body></html>
            """);
        Server.Map("/console.html", """
            <!doctype html><html><head><script>
            console.log('hello', 42, {a:1});
            console.warn('careful');
            console.error('bad thing');
            setTimeout(function () { throw new Error('boom'); }, 0);
            </script></head><body>console</body></html>
            """);
        Server.Map("/external.html", """
            <!doctype html><html><head>
            <script src="/local.js"></script>
            <script src="http://example.invalid/x.js"></script>
            </head><body>
            <img src="http://10.0.0.1/x">
            <img src="/missing.png">
            <script>
            window.__fetchResult = 'pending';
            fetch('http://203.0.113.5/data').then(function () { window.__fetchResult = 'loaded'; }, function () { window.__fetchResult = 'failed'; });
            try { new WebSocket('ws://198.51.100.7/socket'); } catch (e) { }
            </script>
            </body></html>
            """);
        Server.Map("/local.js", "window.__local = 1;", "application/javascript");
        Server.Map("/ws.html", """
            <!doctype html><html><head><script>
            window.__echo = null;
            var ws = new WebSocket('ws://' + location.host + '/ws');
            ws.onopen = function () { ws.send('{"requestType":"ReadWrite","commands":[{"symbol":"ping"}]}'); };
            ws.onmessage = function (e) { window.__echo = e.data; };
            </script></head><body>ws</body></html>
            """);
        Server.Map("/controls.html", """
            <!doctype html><html><head><script>
            var n = 0;
            var t = setInterval(function () {
              var d = document.createElement('div'); d.setAttribute('data-tchmi-type', 'TcHmi.Controls.System.TcHmiButton');
              document.body.appendChild(d);
              if (++n === 5) { clearInterval(t); window.__ready = true; }
            }, 60);
            </script></head><body></body></html>
            """);
        Server.Map("/tall.html", """
            <!doctype html><html><body style="margin:0"><div style="width:300px;height:1500px;background:#0a0"></div></body></html>
            """);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        await Server.DisposeAsync();
    }
}

[CollectionDefinition("HmiPreviewBrowser", DisableParallelization = true)]
public sealed class HmiPreviewBrowserCollection : ICollectionFixture<PreviewBrowserFixture>;

[Collection("HmiPreviewBrowser")]
public sealed class HmiPreviewBrowserTests(PreviewBrowserFixture fixture)
{
    private static readonly TimeSpan Load = TimeSpan.FromSeconds(20);

    private string Url(string path) => fixture.Server.BaseUrl + path;

    [BrowserFact]
    public async Task Screenshot_IsPngOfTheRequestedViewport()
    {
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(800, 600)))
        {
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
            var png = await lease.Page.CaptureScreenshotAsync();
            Assert.Equal((800, 600), PngSize(png));
        }

        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(640, 360, 1.5)))
        {
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
            Assert.Equal((960, 540), PngSize(await lease.Page.CaptureScreenshotAsync()));
            // Clip is in CSS pixels; the image is scaled by the device scale.
            Assert.Equal((150, 75), PngSize(await lease.Page.CaptureScreenshotAsync(new PreviewRect(10, 20, 100, 50))));
        }
    }

    [BrowserFact]
    public async Task FullPageScreenshot_CoversTheDocument()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/tall.html"), new PreviewViewport(400, 300));
        await lease.Page.NavigateAsync(Url("/tall.html"), Load);
        Assert.Equal((400, 1500), PngSize(await lease.Page.CaptureScreenshotAsync(fullPage: true)));
        // The viewport is unchanged afterwards.
        Assert.Equal((400, 300), PngSize(await lease.Page.CaptureScreenshotAsync()));
    }

    [BrowserFact]
    public async Task InitScript_RunsBeforePageScripts_AndIsClearedOnTheNextLease()
    {
        var viewport = new PreviewViewport(500, 400);
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/order.html"), viewport))
        {
            await lease.Page.AddInitScriptAsync("window.__order = ['init'];");
            await lease.Page.NavigateAsync(Url("/order.html"), Load);
            var order = await lease.Page.EvaluateAsync("window.__order");
            Assert.Equal(["init", "page"], order.EnumerateArray().Select(e => e.GetString()).ToArray());
        }

        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/order.html"), viewport))
        {
            await lease.Page.NavigateAsync(Url("/order.html"), Load);
            var order = await lease.Page.EvaluateAsync("window.__order");
            Assert.Equal(["page"], order.EnumerateArray().Select(e => e.GetString()).ToArray());
        }
    }

    [BrowserFact]
    public async Task ConsoleMessagesAndExceptions_AreCapturedPerNavigation()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/console.html"), new PreviewViewport(500, 400));
        var page = lease.Page;
        await page.NavigateAsync(Url("/console.html"), Load);
        await WaitUntilAsync(() => page.PageErrors.Count > 0);

        var console = page.ConsoleMessages;
        Assert.Contains(console, m => m.Source == "console" && m.Level == "log" && m.Text.StartsWith("hello 42", StringComparison.Ordinal));
        Assert.Contains(console, m => m.Source == "console" && m.Level == "warning" && m.Text == "careful");
        Assert.Contains(console, m => m.Source == "console" && m.Level == "error" && m.Text == "bad thing");
        var error = Assert.Single(page.PageErrors);
        Assert.Contains("boom", error.Text, StringComparison.Ordinal);
        Assert.EndsWith("/console.html", error.Url);

        await page.NavigateAsync(Url("/plain.html"), Load);
        Assert.DoesNotContain(page.ConsoleMessages, m => m.Text.Contains("boom", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task ExternalRequests_AreBlockedAndRecorded_WhileLoopbackLoads()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/external.html"), new PreviewViewport(500, 400));
        var page = lease.Page;
        await page.NavigateAsync(Url("/external.html"), Load);
        await WaitUntilAsync(async () => (await page.EvaluateAsync("window.__fetchResult")).GetString() != "pending");

        Assert.Equal(1, (await page.EvaluateAsync("window.__local")).GetInt32());
        Assert.Equal("failed", (await page.EvaluateAsync("window.__fetchResult")).GetString());

        var blocked = page.BlockedRequests;
        Assert.Contains(blocked, b => b.Url == "http://example.invalid/x.js" && b.ResourceType == "Script");
        Assert.Contains(blocked, b => b.Url == "http://10.0.0.1/x" && b.ResourceType == "Image");
        Assert.Contains(blocked, b => b.Url == "http://203.0.113.5/data");
        Assert.Contains(blocked, b => b.Url == "ws://198.51.100.7/socket" && b.ResourceType == "WebSocket");
        Assert.DoesNotContain(blocked, b => b.Url.Contains("127.0.0.1", StringComparison.Ordinal));

        // The 404 is a failed request; the blocked ones are not repeated there.
        var failed = page.FailedRequests;
        Assert.Contains(failed, f => f.Url.EndsWith("/missing.png", StringComparison.Ordinal) && f.Status == 404);
        Assert.DoesNotContain(failed, f => f.Url.Contains("example.invalid", StringComparison.Ordinal) || f.Url.Contains("10.0.0.1", StringComparison.Ordinal));

        // Fetch does not see WebSocket handshakes; the dead proxy refuses the socket instead.
        await WaitUntilAsync(() => page.ConsoleMessages.Any(m => m.Text.Contains("ERR_PROXY_CONNECTION_FAILED", StringComparison.Ordinal)));
        Assert.Contains(page.ConsoleMessages, m => m.Text.Contains("198.51.100.7", StringComparison.Ordinal) && m.Text.Contains("ERR_PROXY_CONNECTION_FAILED", StringComparison.Ordinal));
        // The server only ever saw loopback requests of its own.
        Assert.Contains("/local.js", fixture.Server.Requests);
    }

    [BrowserFact]
    public async Task NavigatingAwayFromLoopback_IsRefused()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(500, 400));
        await Assert.ThrowsAsync<ArgumentException>(() => lease.Page.NavigateAsync("http://example.invalid/", Load));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Browser.AcquirePageAsync("http://10.0.0.1/", new PreviewViewport(500, 400)));
    }

    [BrowserFact]
    public async Task WebSocketFrames_AreRecorded()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/ws.html"), new PreviewViewport(500, 400));
        var page = lease.Page;
        await page.NavigateAsync(Url("/ws.html"), Load);
        await WaitUntilAsync(async () => (await page.EvaluateAsync("window.__echo")).ValueKind == JsonValueKind.String);
        await WaitUntilAsync(() => page.WebSocketFrames.Any(f => !f.Sent));

        var frames = page.WebSocketFrames;
        var sent = Assert.Single(frames, f => f.Sent);
        var received = Assert.Single(frames, f => !f.Sent);
        Assert.Contains("\"symbol\":\"ping\"", sent.Payload, StringComparison.Ordinal);
        Assert.Equal(sent.Payload, received.Payload);
        Assert.Equal($"ws://127.0.0.1:{fixture.Server.Port}/ws", sent.Url);
        Assert.Equal(1, sent.Opcode);
        Assert.False(sent.Truncated);
    }

    [BrowserFact]
    public async Task WaitFor_WaitsUntilTheValueIsStable()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/controls.html"), new PreviewViewport(500, 400));
        var page = lease.Page;
        await page.NavigateAsync(Url("/controls.html"), Load);
        var result = await page.WaitForAsync(
            "window.__ready === true ? document.querySelectorAll('[data-tchmi-type]').length : (window.__ready === undefined ? undefined : false)",
            stableFor: TimeSpan.FromMilliseconds(300),
            timeout: TimeSpan.FromSeconds(10));
        Assert.True(result.Satisfied);
        Assert.Equal(5, result.LastValue.GetInt32());

        var never = await page.WaitForAsync("false", TimeSpan.Zero, TimeSpan.FromMilliseconds(400));
        Assert.False(never.Satisfied);
        var throwing = await page.WaitForAsync("TcHmi.Server.isWebsocketReady()", TimeSpan.Zero, TimeSpan.FromMilliseconds(400));
        Assert.False(throwing.Satisfied);
    }

    [BrowserFact]
    public async Task Evaluate_ReportsScriptErrors()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(500, 400));
        await lease.Page.NavigateAsync(Url("/plain.html"), Load);
        Assert.Equal(JsonValueKind.Undefined, (await lease.Page.EvaluateAsync("undefined")).ValueKind);
        var ex = await Assert.ThrowsAsync<PreviewScriptException>(() => lease.Page.EvaluateAsync("nope.nothing"));
        Assert.Contains("nope", ex.Message, StringComparison.Ordinal);
    }

    [BrowserFact]
    public async Task Pages_ArePooledPerOriginAndViewport_AndSerialized()
    {
        var viewport = new PreviewViewport(320, 240);
        string first;
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport))
            first = lease.Page.TargetId;
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/order.html"), viewport))
            Assert.Equal(first, lease.Page.TargetId);
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(321, 240)))
            Assert.NotEqual(first, lease.Page.TargetId);

        // A second caller for the same page waits for the first lease.
        var held = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport);
        var waiting = fixture.Browser.AcquirePageAsync(Url("/plain.html"), viewport);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        await held.DisposeAsync();
        await using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(first, second.Page.TargetId);
    }

    [BrowserFact]
    public async Task Session_NeverSendsInput()
    {
        await using (var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(500, 400)))
        {
            await lease.Page.NavigateAsync(Url("/plain.html"), Load);
            await lease.Page.CaptureScreenshotAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Browser.Connection!.SendAsync(
                "Input.dispatchMouseEvent", new { type = "mousePressed", x = 1, y = 1 }, lease.Page.SessionId));
        }
        var sent = fixture.Browser.Connection!.SentMethods;
        Assert.Contains("Page.captureScreenshot", sent);
        Assert.DoesNotContain(sent, m => m.StartsWith("Input.", StringComparison.OrdinalIgnoreCase));
        // And no public member of the preview API is about input.
        foreach (var type in new[] { typeof(HmiPreviewPage), typeof(HmiPreviewBrowser), typeof(CdpConnection) })
            Assert.DoesNotContain(type.GetMethods(), m => m.IsPublic && m.Name.Contains("Input", StringComparison.OrdinalIgnoreCase));
    }

    [BrowserFact]
    public async Task Browser_UsesAPerInstanceProfileUnderLocalAppData()
    {
        await using var lease = await fixture.Browser.AcquirePageAsync(Url("/plain.html"), new PreviewViewport(500, 400));
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-edge");
        Assert.StartsWith(root + Path.DirectorySeparatorChar, fixture.Browser.UserDataDir, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Environment.ProcessId + "-", Path.GetFileName(fixture.Browser.UserDataDir), StringComparison.Ordinal);
    }

    internal static (int Width, int Height) PngSize(byte[] png)
    {
        Assert.True(png.Length > 24);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    internal static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition, double seconds = 10)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (stopwatch.Elapsed.TotalSeconds > seconds)
                throw new TimeoutException("Condition not met in time.");
            await Task.Delay(50);
        }
    }
}

/// <summary>Lifecycle tests: each starts its own browser.</summary>
[Collection("HmiPreviewBrowser")]
public sealed class HmiPreviewBrowserLifecycleTests(PreviewBrowserFixture fixture)
{
    private static readonly TimeSpan Load = TimeSpan.FromSeconds(20);

    [BrowserFact]
    public async Task Dispose_KillsTheBrowserProcessTree_AndDeletesTheProfile()
    {
        var browser = new HmiPreviewBrowser();
        int pid;
        string profile;
        await using (var lease = await browser.AcquirePageAsync(fixture.Server.BaseUrl + "/plain.html", new PreviewViewport(300, 200)))
        {
            await lease.Page.NavigateAsync(fixture.Server.BaseUrl + "/plain.html", Load);
            pid = browser.BrowserProcessId!.Value;
            profile = browser.UserDataDir!;
            Assert.True(browser.HasKillOnCloseJob);
        }
        var tree = ProcessesUsingProfile(profile);
        Assert.Contains(pid, tree);
        Assert.True(tree.Count > 1, "Edge runs renderer and utility processes as children.");

        await browser.DisposeAsync();

        Assert.False(browser.IsRunning);
        Assert.Empty(ProcessesUsingProfile(profile));
        Assert.False(Directory.Exists(profile));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => browser.AcquirePageAsync(fixture.Server.BaseUrl + "/plain.html", new PreviewViewport(300, 200)));
    }

    [BrowserFact]
    public async Task IdlePages_AreClosed_AndTheBrowserWithTheLastOne()
    {
        await using var browser = new HmiPreviewBrowser(new HmiPreviewBrowserOptions
        {
            PageIdleTimeout = TimeSpan.FromMilliseconds(500),
            SweepInterval = TimeSpan.FromMilliseconds(100),
        });
        string profile;
        await using (var lease = await browser.AcquirePageAsync(fixture.Server.BaseUrl + "/plain.html", new PreviewViewport(300, 200)))
        {
            await lease.Page.NavigateAsync(fixture.Server.BaseUrl + "/plain.html", Load);
            profile = browser.UserDataDir!;
            // A leased page is never swept, however long the call takes.
            await Task.Delay(900);
            Assert.Equal(1, browser.PageCount);
            Assert.True(browser.IsRunning);
        }

        await HmiPreviewBrowserTests.WaitUntilAsync(() => browser.PageCount == 0 && !browser.IsRunning);
        await HmiPreviewBrowserTests.WaitUntilAsync(() => ProcessesUsingProfile(profile).Count == 0);

        // The next call starts a fresh browser.
        await using (var lease = await browser.AcquirePageAsync(fixture.Server.BaseUrl + "/plain.html", new PreviewViewport(300, 200)))
        {
            await lease.Page.NavigateAsync(fixture.Server.BaseUrl + "/plain.html", Load);
            Assert.NotEqual(profile, browser.UserDataDir);
        }
    }

    [BrowserFact]
    public async Task BrowserDeath_FailsPendingCallsFast_AndTheNextLeaseRelaunches()
    {
        await using var browser = new HmiPreviewBrowser();
        var url = fixture.Server.BaseUrl + "/plain.html";
        int firstPid;
        await using (var lease = await browser.AcquirePageAsync(url, new PreviewViewport(300, 200)))
        {
            await lease.Page.NavigateAsync(url, Load);
            firstPid = browser.BrowserProcessId!.Value;
            var pending = lease.Page.EvaluateAsync("new Promise(function () {})", TimeSpan.FromSeconds(60));
            await Task.Delay(200);
            var stopwatch = Stopwatch.StartNew();
            using (var process = Process.GetProcessById(firstPid))
                process.Kill(entireProcessTree: true);
            await Assert.ThrowsAsync<CdpConnectionClosedException>(() => pending);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed}");
            Assert.True(lease.Page.IsBroken);
        }

        await using (var lease = await browser.AcquirePageAsync(url, new PreviewViewport(300, 200)))
        {
            await lease.Page.NavigateAsync(url, Load);
            Assert.NotEqual(firstPid, browser.BrowserProcessId);
        }
    }

    [BrowserFact]
    public async Task ConcurrentLeases_OnDifferentPages_RunInParallel()
    {
        await using var browser = new HmiPreviewBrowser();
        var url = fixture.Server.BaseUrl + "/plain.html";
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            await using var lease = await browser.AcquirePageAsync(url, new PreviewViewport(200 + i, 150));
            await lease.Page.NavigateAsync(url, Load);
            return HmiPreviewBrowserTests.PngSize(await lease.Page.CaptureScreenshotAsync());
        }));
        Assert.Equal(Enumerable.Range(0, 4).Select(i => (200 + i, 150)), results);
        Assert.Equal(4, browser.PageCount);
    }

    private static List<int> ProcessesUsingProfile(string profile)
    {
        var result = new List<int>();
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe' OR Name = 'chrome.exe'");
        foreach (var item in searcher.Get().Cast<System.Management.ManagementObject>())
        {
            using (item)
            {
                if (item["CommandLine"] is string commandLine && commandLine.Contains("--user-data-dir=" + profile, StringComparison.OrdinalIgnoreCase))
                    result.Add(Convert.ToInt32(item["ProcessId"]));
            }
        }
        return result;
    }
}
