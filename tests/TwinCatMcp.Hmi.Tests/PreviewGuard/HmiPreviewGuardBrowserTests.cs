using System.Text.Json;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Tests.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewGuard;

/// <summary>One browser and one fake TcHmi server for the guard browser tests.</summary>
public sealed class GuardBrowserFixture : IAsyncLifetime
{
    // The page dials a port nobody listens on, as engineering.html does after the IDE moved the server; the guard
    // must point the socket back at the server that served the page.
    internal static readonly int StalePort = GuardTestServer.FreePort();

    private static readonly string Page = """
        <!doctype html>
        <html><body><script>
        window.received = [];
        var pending = {};
        window.socket = new WebSocket('ws://127.0.0.1:STALE_PORT/ws');
        socket.onmessage = function (e) {
          received.push(e.data);
          var r = JSON.parse(e.data);
          var p = pending[r.id];
          if (p) { delete pending[r.id]; p(r); }
        };
        var ready = new Promise(function (res) { socket.onopen = function () { res(true); }; });
        // Sends a request the way TcHmi's ServerManager does and resolves with the response to its id.
        window.rq = function (obj) {
          return ready.then(function () {
            return new Promise(function (res) {
              pending[obj.id] = res;
              socket.send(typeof obj === 'string' ? obj : JSON.stringify(obj));
              setTimeout(function () { if (pending[obj.id]) { delete pending[obj.id]; res({ timeout: true }); } }, 3000);
            });
          });
        };
        </script></body></html>
        """.Replace("STALE_PORT", StalePort.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal GuardTestServer Server { get; } = new(Page);

    internal HmiPreviewBrowser Browser { get; } = new();

    internal string Url => Server.BaseUrl + "/page.html";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        await Server.DisposeAsync();
    }
}

/// <summary>
/// The guard in a real headless browser against <see cref="GuardTestServer"/>: reads reach the server, writes and
/// unknown function calls never do, the page gets an error response for each dropped request, and every drop is
/// recorded for <see cref="HmiPreviewGuard.ReadBlockedAsync"/>.
/// </summary>
public sealed class HmiPreviewGuardBrowserTests(GuardBrowserFixture fixture) : IClassFixture<GuardBrowserFixture>
{
    private static readonly HmiPreviewAllowList TestAllowList = new(
        ["ReadWrite", "Subscription"],
        ["SendErrorMessage"],
        ["ListSymbols", "GetCurrentUser"],
        ["__FrameworkHandshake"]);

    private static HmiPreviewGuardOptions Options(bool block = true) => new()
    {
        BlockWrites = block,
        DataSymbolPrefixes = ["PLC1"],
        AllowList = TestAllowList,
    };

    private async Task<HmiPreviewLease> OpenAsync(HmiPreviewGuardOptions? options)
    {
        var lease = await fixture.Browser.AcquirePageAsync(fixture.Url, new PreviewViewport(800, 600));
        if (options is not null)
            await HmiPreviewGuard.InstallAsync(lease.Page, options);
        await lease.Page.NavigateAsync(fixture.Url, TimeSpan.FromSeconds(15));
        return lease;
    }

    private static async Task<JsonElement> RequestAsync(HmiPreviewPage page, string requestJson)
        => (await page.EvaluateAsync($"rq({requestJson})", TimeSpan.FromSeconds(10))).Clone();

    private bool ServerSaw(string marker) => fixture.Server.Frames.Any(f => f.Contains(marker, StringComparison.Ordinal));

    [BrowserFact]
    public async Task DataRead_ReachesTheServer_AndGetsItsAnswer()
    {
        await using var lease = await OpenAsync(Options());
        var response = await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":11,"commands":[{"symbol":"PLC1.MAIN.readMe","commandOptions":["SendErrorMessage"]}]}""");

        Assert.Equal(11, response.GetProperty("id").GetInt32());
        Assert.Equal(42, response.GetProperty("commands")[0].GetProperty("readValue").GetInt32());
        Assert.True(ServerSaw("PLC1.MAIN.readMe"));
        Assert.Empty(await HmiPreviewGuard.ReadBlockedAsync(lease.Page));
    }

    [BrowserFact]
    public async Task Subscription_AndReadOnlyFunction_ReachTheServer()
    {
        await using var lease = await OpenAsync(Options());
        var sub = await RequestAsync(lease.Page, """{"requestType":"Subscription","id":12,"intervalTime":500,"commands":[{"symbol":"PLC1.MAIN.subscribed"},{"symbol":"PLC1.MAIN.arr[3]"},{"symbol":"PLC1.MAIN.st::member"}]}""");
        var fn = await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":13,"commands":[{"symbol":"ListSymbols"}]}""");

        Assert.Equal(3, sub.GetProperty("commands").GetArrayLength());
        Assert.Equal(13, fn.GetProperty("id").GetInt32());
        Assert.True(ServerSaw("PLC1.MAIN.subscribed"));
        Assert.True(ServerSaw("\"ListSymbols\""));
        var report = await HmiPreviewGuard.ReadReportAsync(lease.Page);
        Assert.Empty(report.Blocked);
        Assert.Equal(2, report.AllowedFrames);
    }

    [BrowserFact]
    public async Task DataWrite_IsDropped_Recorded_AndAnsweredWithAnError()
    {
        await using var lease = await OpenAsync(Options());
        var response = await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":21,"commands":[{"symbol":"PLC1.MAIN.writeMe","writeValue":7}]}""");

        // The page's callback gets the request's id with an error for the command, not a timeout.
        Assert.False(response.TryGetProperty("timeout", out _));
        Assert.Equal(21, response.GetProperty("id").GetInt32());
        Assert.Equal("ReadWrite", response.GetProperty("requestType").GetString());
        var command = response.GetProperty("commands")[0];
        Assert.Equal("PLC1.MAIN.writeMe", command.GetProperty("symbol").GetString());
        Assert.Equal("BLOCKED_BY_PREVIEW_GUARD", command.GetProperty("error").GetProperty("message").GetString());
        Assert.NotEqual(0, command.GetProperty("error").GetProperty("code").GetInt32());

        await Task.Delay(200);
        Assert.False(ServerSaw("PLC1.MAIN.writeMe"));
        var blocked = Assert.Single(await HmiPreviewGuard.ReadBlockedAsync(lease.Page));
        Assert.Equal(("websocket", "write", "PLC1.MAIN.writeMe", "ReadWrite", "21", "7", false),
            (blocked.Channel, blocked.Kind, blocked.Symbol, blocked.RequestType, blocked.RequestId, blocked.Value, blocked.Passed));
    }

    [BrowserFact]
    public async Task FunctionCalls_WithAndWithoutWriteValue_AreDropped()
    {
        await using var lease = await OpenAsync(Options());
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":31,"commands":[{"symbol":"Logout"}]}""");
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":32,"commands":[{"symbol":"Login","writeValue":{"userName":"u","password":"secret-pw"}}]}""");
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":33,"commands":[{"symbol":"PLC1"}]}""");

        await Task.Delay(200);
        Assert.False(ServerSaw("Logout"));
        Assert.False(ServerSaw("Login"));
        Assert.False(ServerSaw("\"PLC1\""));
        var blocked = await HmiPreviewGuard.ReadBlockedAsync(lease.Page);
        Assert.Equal(["functionCall:Logout:", "functionCall:Login:object{userName,password}", "functionCall:PLC1:"],
            blocked.Select(b => $"{b.Kind}:{b.Symbol}:{b.Value}"));
        // The value summary never carries the content of a string.
        Assert.DoesNotContain(blocked, b => (b.Value ?? "").Contains("secret", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task MixedFrame_IsDroppedWhole_AndEveryCommandGetsAnError()
    {
        await using var lease = await OpenAsync(Options());
        var response = await RequestAsync(lease.Page,
            """{"requestType":"ReadWrite","id":41,"commands":[{"symbol":"PLC1.MAIN.mixedRead"},{"symbol":"PLC1.MAIN.mixedWrite","writeValue":"abcdef"}]}""");

        Assert.Equal(2, response.GetProperty("commands").GetArrayLength());
        Assert.All(response.GetProperty("commands").EnumerateArray(), c => Assert.True(c.TryGetProperty("error", out _)));
        await Task.Delay(200);
        Assert.False(ServerSaw("mixedRead"));
        var blocked = Assert.Single(await HmiPreviewGuard.ReadBlockedAsync(lease.Page));
        Assert.Equal(("write", "PLC1.MAIN.mixedWrite", "string(6)"), (blocked.Kind, blocked.Symbol, blocked.Value));
    }

    [BrowserFact]
    public async Task UnknownOptions_RequestTypes_AndUnreadableFrames_AreDropped()
    {
        await using var lease = await OpenAsync(Options());
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":51,"commands":[{"symbol":"PLC1.MAIN.opt","commandOptions":["Delete"]}]}""");
        await RequestAsync(lease.Page, """{"requestType":"Upload","id":52,"commands":[{"symbol":"PLC1.MAIN.upload"}]}""");
        await RequestAsync(lease.Page, """{"requestType":"Subscription","id":53,"commands":[{"symbol":"PLC1.MAIN.subWrite","writeValue":true}]}""");
        await lease.Page.EvaluateAsync("socket.send('not json'); socket.send(new Uint8Array([1,2,3])); socket.send('[1]'); true");

        await Task.Delay(300);
        Assert.Empty(fixture.Server.Frames.Where(f => f.Contains("PLC1.MAIN.opt", StringComparison.Ordinal)
            || f.Contains("upload", StringComparison.Ordinal) || f.Contains("subWrite", StringComparison.Ordinal) || f == "not json" || f == "[1]"));
        var blocked = await HmiPreviewGuard.ReadBlockedAsync(lease.Page);
        Assert.Equal(["commandOption", "requestType", "write", "malformed", "binary", "malformed"], blocked.Select(b => b.Kind));
        Assert.Equal("command option Delete", blocked[0].Detail);
    }

    [BrowserFact]
    public async Task HttpWrites_AreRefused_AndReadsPass()
    {
        await using var lease = await OpenAsync(Options());
        var result = await lease.Page.EvaluateAsync("""
            (async function () {
              var out = {};
              out.get = (await fetch('/data.json')).status;
              try { await fetch('/post', { method: 'POST', body: 'x' }); out.fetchPost = 'sent'; } catch (e) { out.fetchPost = 'refused'; }
              out.xhrPost = await new Promise(function (res) {
                var x = new XMLHttpRequest(); x.open('PUT', '/post');
                x.onload = function () { res('loaded'); }; x.onerror = function () { res('error'); };
                x.send('y');
              });
              out.beacon = navigator.sendBeacon('/post', 'z');
              return out;
            })()
            """, TimeSpan.FromSeconds(10));

        Assert.Equal(200, result.GetProperty("get").GetInt32());
        Assert.Equal("refused", result.GetProperty("fetchPost").GetString());
        Assert.Equal("error", result.GetProperty("xhrPost").GetString());
        Assert.False(result.GetProperty("beacon").GetBoolean());
        await Task.Delay(200);
        Assert.DoesNotContain(fixture.Server.Requests, r => r.EndsWith(" /post", StringComparison.Ordinal));
        var blocked = await HmiPreviewGuard.ReadBlockedAsync(lease.Page);
        Assert.All(blocked, b => Assert.Equal(("http", "httpMethod"), (b.Channel, b.Kind)));
        Assert.Equal(["POST", "PUT", "POST"], blocked.Select(b => b.Detail!.Split(' ')[0]));
    }

    [BrowserFact]
    public async Task StaleSocketPort_IsPointedAtThePagesServer()
    {
        await using var lease = await OpenAsync(Options());
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":61,"commands":[{"symbol":"PLC1.MAIN.redirected"}]}""");

        Assert.True(ServerSaw("PLC1.MAIN.redirected"));
        var report = await HmiPreviewGuard.ReadReportAsync(lease.Page);
        var redirect = Assert.Single(report.Redirects);
        Assert.Equal($"ws://127.0.0.1:{GuardBrowserFixture.StalePort}", redirect.From);
        Assert.Equal($"ws://127.0.0.1:{fixture.Server.Port}", redirect.To);
        Assert.Equal(fixture.Server.BaseUrl.Replace("http", "ws") + "/ws", (await lease.Page.EvaluateAsync("socket.url")).GetString());
    }

    [BrowserFact]
    public async Task PageCannotUnwrapTheGuard()
    {
        await using var lease = await OpenAsync(Options());
        // Sloppy-mode assignments fail silently; the guard stays in place.
        await lease.Page.EvaluateAsync("""
            (function () {
              try { WebSocket.prototype.send = function () { }; } catch (e) { }
              try { delete WebSocket.prototype.send; } catch (e) { }
              try { window.__tcmcpGuard = { version: 1 }; } catch (e) { }
              try { Object.defineProperty(window, '__tcmcpGuard', { value: null }); } catch (e) { }
              return true;
            })()
            """);
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":71,"commands":[{"symbol":"PLC1.MAIN.afterTamper","writeValue":1}]}""");

        await Task.Delay(200);
        Assert.False(ServerSaw("afterTamper"));
        Assert.Equal("afterTamper", Assert.Single(await HmiPreviewGuard.ReadBlockedAsync(lease.Page)).Symbol!.Split('.')[^1]);
    }

    [BrowserFact]
    public async Task SocketOfAScriptCreatedFrame_IsGuardedToo()
    {
        await using var lease = await OpenAsync(Options());
        // A fresh about:blank frame has its own, unwrapped WebSocket unless the init script ran in it as well.
        var result = await lease.Page.EvaluateAsync($$"""
            new Promise(function (resolve) {
              var frame = document.createElement('iframe');
              document.body.appendChild(frame);
              var guarded = !!frame.contentWindow.__tcmcpGuard;
              var ws = new frame.contentWindow.WebSocket('ws://127.0.0.1:{{fixture.Server.Port}}/ws');
              ws.onopen = function () {
                ws.send(JSON.stringify({ requestType: 'ReadWrite', id: 101, commands: [{ symbol: 'PLC1.MAIN.fromFrame', writeValue: 1 }] }));
                setTimeout(function () { resolve(guarded); }, 300);
              };
              ws.onerror = function () { resolve('error'); };
            })
            """, TimeSpan.FromSeconds(10));

        Assert.True(result.GetBoolean());
        Assert.False(ServerSaw("fromFrame"));
    }

    [BrowserFact]
    public async Task MonitorMode_LetsWritesThrough_AndRecordsThem()
    {
        await using var lease = await OpenAsync(Options(block: false));
        var response = await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":81,"commands":[{"symbol":"PLC1.MAIN.monitored","writeValue":3}]}""");

        Assert.Equal(42, response.GetProperty("commands")[0].GetProperty("readValue").GetInt32());
        Assert.True(ServerSaw("PLC1.MAIN.monitored"));
        var report = await HmiPreviewGuard.ReadReportAsync(lease.Page);
        Assert.False(report.BlockWrites);
        var blocked = Assert.Single(report.Blocked);
        Assert.True(blocked.Passed);
        Assert.Equal("write", blocked.Kind);
    }

    [BrowserFact]
    public async Task ReadBlocked_Throws_WhenThePageRanWithoutTheGuard()
    {
        await using var lease = await OpenAsync(options: null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HmiPreviewGuard.ReadBlockedAsync(lease.Page));
    }

    [BrowserFact]
    public async Task GuardIsInstalledAgainAfterReload()
    {
        await using var lease = await OpenAsync(Options());
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":91,"commands":[{"symbol":"PLC1.MAIN.beforeReload","writeValue":1}]}""");
        await lease.Page.NavigateAsync(fixture.Url, TimeSpan.FromSeconds(15));
        await RequestAsync(lease.Page, """{"requestType":"ReadWrite","id":92,"commands":[{"symbol":"PLC1.MAIN.afterReload","writeValue":1}]}""");

        await Task.Delay(200);
        Assert.False(ServerSaw("afterReload"));
        // The record is per document.
        Assert.Equal("PLC1.MAIN.afterReload", Assert.Single(await HmiPreviewGuard.ReadBlockedAsync(lease.Page)).Symbol);
    }
}
