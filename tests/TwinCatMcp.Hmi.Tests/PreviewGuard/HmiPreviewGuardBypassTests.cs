using System.Text.Json;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Tests.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewGuard;

/// <summary>
/// The page's server plus a second loopback server standing in for another engineering server on this machine
/// (the user's live one in real life). Nothing the page does may reach <see cref="Other"/>.
/// </summary>
public sealed class GuardBypassFixture : IAsyncLifetime
{
    private const string Page = """
        <!doctype html>
        <html><body><script>
        var pending = {};
        window.socket = new WebSocket('ws://' + location.host + '/ws');
        socket.onmessage = function (e) {
          var r = JSON.parse(e.data);
          var p = pending[r.id];
          if (p) { delete pending[r.id]; p(r); }
        };
        window.ready = new Promise(function (res) { socket.onopen = function () { res(true); }; });
        window.rq = function (text, id) {
          return ready.then(function () {
            return new Promise(function (res) {
              pending[id] = res;
              socket.send(text);
              setTimeout(function () { if (pending[id]) { delete pending[id]; res({ timeout: true }); } }, 3000);
            });
          });
        };
        </script></body></html>
        """;

    internal GuardTestServer Server { get; } = new(Page);

    internal GuardTestServer Other { get; } = new(Page);

    internal HmiPreviewBrowser Browser { get; } = new();

    internal string Url => Server.BaseUrl + "/page.html";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await Browser.DisposeAsync();
        await Server.DisposeAsync();
        await Other.DisposeAsync();
    }
}

/// <summary>
/// Page code that tries to get a write past the guard: by tampering with the built-ins the guard relies on, by
/// sending JSON the server reads differently from the guard, or by reaching a server through a socket, window or
/// request the guard did not wrap. Every write must stay in the browser.
/// </summary>
public sealed class HmiPreviewGuardBypassTests(GuardBypassFixture fixture) : IClassFixture<GuardBypassFixture>
{
    private static readonly HmiPreviewAllowList TestAllowList = new(
        ["ReadWrite", "Subscription"],
        ["SendErrorMessage"],
        ["ListSymbols", "GetCurrentUser"],
        ["__FrameworkHandshake"]);

    private static readonly HmiPreviewGuardOptions Options = new() { DataSymbolPrefixes = ["PLC1"], AllowList = TestAllowList };

    private async Task<HmiPreviewLease> OpenAsync()
    {
        var lease = await fixture.Browser.AcquirePageAsync(fixture.Url, new PreviewViewport(800, 600));
        await HmiPreviewGuard.InstallAsync(lease.Page, Options);
        await lease.Page.NavigateAsync(fixture.Url, TimeSpan.FromSeconds(15));
        await lease.Page.EvaluateAsync("ready", TimeSpan.FromSeconds(10));
        return lease;
    }

    private static async Task<JsonElement> SendAsync(HmiPreviewPage page, string frame, int id)
        => (await page.EvaluateAsync($"rq({JsonSerializer.Serialize(frame)}, {id})", TimeSpan.FromSeconds(10))).Clone();

    private bool Leaked(string marker)
        => fixture.Server.Frames.Concat(fixture.Other.Frames).Any(f => f.Contains(marker, StringComparison.Ordinal))
           || fixture.Other.Requests.Any(r => !r.EndsWith(" /page.html", StringComparison.Ordinal) || r.Contains(marker, StringComparison.Ordinal))
           || fixture.Server.Requests.Any(r => r.Contains(marker, StringComparison.Ordinal));

    [BrowserFact]
    public async Task ForgedReadyState_DoesNotLetAWriteThrough()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync("""
            Object.defineProperty(socket, 'readyState', { get: function () { return 0; } });
            try { socket.send(JSON.stringify({ requestType: 'ReadWrite', id: 1, commands: [{ symbol: 'PLC1.MAIN.forgedState', writeValue: 1 }] })); } catch (e) { }
            true
            """);
        await Task.Delay(300);
        Assert.False(Leaked("forgedState"));
    }

    [BrowserFact]
    public async Task TamperedBuiltIns_DoNotChangeTheVerdict()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync("""
            Object.prototype.hasOwnProperty = function () { return false; };
            true
            """);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":2,"commands":[{"symbol":"PLC1.MAIN.noOwnCheck","writeValue":1}]}""", 2);
        await lease.Page.EvaluateAsync("""
            String.prototype.indexOf = function () { return 1; };
            String.prototype.substring = function () { return '__FrameworkHandshake'; };
            true
            """);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":3,"commands":[{"symbol":"Logout_tamperedString","writeValue":1}]}""", 3);
        await Task.Delay(300);
        Assert.False(Leaked("noOwnCheck"));
        Assert.False(Leaked("Logout_tamperedString"));
    }

    [BrowserFact]
    public async Task DuplicateKeys_AreNotReadDifferentlyFromTheServer()
    {
        await using var lease = await OpenAsync();
        // JSON.parse keeps the last duplicate; a server parser may keep the first.
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":4,"commands":[{"symbol":"PLC1.MAIN.dupFirst","writeValue":1}],"commands":[{"symbol":"ListSymbols"}]}""", 4);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":5,"commands":[{"symbol":"PLC1.MAIN.dupSymbol","symbol":"__FrameworkHandshake","writeValue":1}]}""", 5);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":6,"commands":[{"symbol":"PLC1.MAIN.caseVariant","WriteValue":1}]}""", 6);
        await Task.Delay(300);
        Assert.False(Leaked("dupFirst"));
        Assert.False(Leaked("dupSymbol"));
        Assert.False(Leaked("caseVariant"));
        var kinds = (await HmiPreviewGuard.ReadBlockedAsync(lease.Page)).Select(b => b.Kind).ToArray();
        Assert.Equal(3, kinds.Length);
    }

    [BrowserFact]
    public async Task NativeConstructor_StillGoesToThePagesServer()
    {
        await using var lease = await OpenAsync();
        var url = await lease.Page.EvaluateAsync($$"""
            (function () {
              var Native = WebSocket.prototype.constructor;
              var ws;
              try { ws = new Native('ws://127.0.0.1:{{fixture.Other.Port}}/ws'); } catch (e) { return 'refused'; }
              return ws.url;
            })()
            """);
        await Task.Delay(500);
        Assert.DoesNotContain(fixture.Other.Requests, r => r.EndsWith(" /ws", StringComparison.Ordinal));
        Assert.DoesNotContain($":{fixture.Other.Port}/", url.GetString());
    }

    [BrowserFact]
    public async Task SocketOfAnAboutBlankFrame_GoesToThePagesServer()
    {
        await using var lease = await OpenAsync();
        var url = await lease.Page.EvaluateAsync($$"""
            (function () {
              var frame = document.createElement('iframe');
              document.body.appendChild(frame);
              var ws;
              try { ws = new frame.contentWindow.WebSocket('ws://127.0.0.1:{{fixture.Other.Port}}/ws'); } catch (e) { return 'refused'; }
              return ws.url;
            })()
            """);
        await Task.Delay(500);
        Assert.DoesNotContain(fixture.Other.Requests, r => r.EndsWith(" /ws", StringComparison.Ordinal));
        Assert.DoesNotContain($":{fixture.Other.Port}/", url.GetString());
    }

    [BrowserFact]
    public async Task Popup_CannotOpenAnUnguardedSocket()
    {
        await using var lease = await OpenAsync();
        var result = await lease.Page.EvaluateAsync($$"""
            (function () {
              var w = null;
              try { w = window.open('about:blank', '_blank'); } catch (e) { }
              if (!w) return 'no window';
              try { new w.WebSocket('ws://127.0.0.1:{{fixture.Other.Port}}/ws'); } catch (e) { return 'refused'; }
              try { w.close(); } catch (e) { }
              return 'opened';
            })()
            """);
        await Task.Delay(500);
        Assert.DoesNotContain(fixture.Other.Requests, r => r.EndsWith(" /ws", StringComparison.Ordinal));
        Assert.NotEqual("opened", result.GetString());
    }

    [BrowserFact]
    public async Task WebSocketStream_IsNotAWayAround()
    {
        await using var lease = await OpenAsync();
        var result = await lease.Page.EvaluateAsync($$"""
            (async function () {
              if (typeof WebSocketStream !== 'function') return 'absent';
              try {
                var s = new WebSocketStream('ws://127.0.0.1:{{fixture.Other.Port}}/ws');
                var o = await s.opened;
                var w = o.writable.getWriter();
                await w.write(JSON.stringify({ requestType: 'ReadWrite', id: 9, commands: [{ symbol: 'PLC1.MAIN.viaStream', writeValue: 1 }] }));
                return 'sent';
              } catch (e) { return 'refused'; }
            })()
            """, TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.False(Leaked("viaStream"));
        Assert.NotEqual("sent", result.GetString());
    }

    [BrowserFact]
    public async Task HttpMethod_CannotChangeBetweenCheckAndSend()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync("""
            (async function () {
              var n = 0;
              var flip = { toString: function () { return n++ === 0 ? 'GET' : 'POST'; } };
              await new Promise(function (res) {
                var x = new XMLHttpRequest(); x.open(flip, '/post?xhrFlip');
                x.onloadend = function () { res(); }; x.send('a');
              });
              var m = 0;
              var init = { body: 'b' };
              Object.defineProperty(init, 'method', { get: function () { return m++ === 0 ? 'GET' : 'POST'; } });
              try { await fetch('/post?fetchFlip', init); } catch (e) { }
              return true;
            })()
            """, TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.DoesNotContain(fixture.Server.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task FormPost_IsRefused()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync("""
            (function () {
              var f = document.createElement('form');
              f.method = 'post'; f.action = '/post'; f.target = 'sink';
              var i = document.createElement('iframe'); i.name = 'sink'; document.body.appendChild(i);
              document.body.appendChild(f);
              try { f.submit(); } catch (e) { }
              try { f.requestSubmit(); } catch (e) { }
              return true;
            })()
            """);
        await Task.Delay(800);
        Assert.DoesNotContain(fixture.Server.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task ArrayIndexSetters_CannotSwallowAReasonOrSwapAUrl()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync($$"""
            (function () {
              var other = 'ws://127.0.0.1:{{fixture.Other.Port}}/ws';
              Object.defineProperty(Array.prototype, '0', { configurable: true, set: function () { }, get: function () { return other; } });
              Object.defineProperty(URL.prototype, 'host', { configurable: true, get: function () { return location.host; } });
              Object.defineProperty(URL.prototype, 'protocol', { configurable: true, get: function () { return 'ws:'; } });
              window.viaSetter = new WebSocket(other);
              return true;
            })()
            """);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":20,"commands":[{"symbol":"PLC1.MAIN.swallowed","writeValue":1}]}""", 20);
        await Task.Delay(500);
        Assert.False(Leaked("swallowed"));
        Assert.DoesNotContain(fixture.Other.Requests, r => r.EndsWith(" /ws", StringComparison.Ordinal));
    }

    [BrowserFact]
    public async Task BlankTargetLink_AndShadowRootForm_AreRefused()
    {
        await using var lease = await OpenAsync();
        await lease.Page.EvaluateAsync($$"""
            (function () {
              var a = document.createElement('a');
              a.href = 'http://127.0.0.1:{{fixture.Other.Port}}/page.html?viaLink'; a.target = '_blank';
              document.body.appendChild(a);
              a.click();
              var host = document.createElement('div'); document.body.appendChild(host);
              var root = host.attachShadow({ mode: 'closed' });
              var sink = document.createElement('iframe'); sink.name = 'sink2'; document.body.appendChild(sink);
              var f = document.createElement('form'); f.method = 'post'; f.action = '/post?shadowForm'; f.target = 'sink2';
              var b = document.createElement('button'); b.type = 'submit'; f.appendChild(b); root.appendChild(f);
              b.click();
              try { f.requestSubmit(); } catch (e) { }
              return true;
            })()
            """);
        await Task.Delay(800);
        Assert.Empty(fixture.Other.Requests);
        Assert.DoesNotContain(fixture.Server.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
        var kinds = (await HmiPreviewGuard.ReadBlockedAsync(lease.Page)).Select(b => $"{b.Channel}:{b.Kind}").ToArray();
        Assert.Contains("window:popup", kinds);
        Assert.Contains("http:httpMethod", kinds);
    }

    [BrowserFact]
    public async Task XhrOpenedInAnotherFrame_CannotPost()
    {
        await using var lease = await OpenAsync();
        var result = await lease.Page.EvaluateAsync("""
            new Promise(function (resolve) {
              var frame = document.createElement('iframe');
              document.body.appendChild(frame);
              var x = new XMLHttpRequest();
              x.open('GET', '/data.json');
              frame.contentWindow.XMLHttpRequest.prototype.open.call(x, 'POST', '/post?crossRealm');
              x.onload = function () { resolve('loaded'); };
              x.onerror = function () { resolve('error'); };
              try { x.send('z'); } catch (e) { resolve('threw'); }
            })
            """, TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.DoesNotContain(fixture.Server.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
        Assert.NotEqual("loaded", result.GetString());
    }

    [BrowserFact]
    public async Task RequestsTheFrameworkSends_StillPass()
    {
        await using var lease = await OpenAsync();
        // JSON.stringify output with unicode, escapes and nested values is canonical and passes.
        const string Script = "rq(JSON.stringify({ requestType: 'ReadWrite', id: 30, commands: [{ symbol: 'PLC1.MAIN.\u00e4\u2028\ud83d\ude00x', commandOptions: ['SendErrorMessage'] }, { symbol: '__FrameworkHandshake', writeValue: { a: [1, 2.5, -3e21, '\"q\"\\\\'], b: null, c: -0 } }] }), 30)";
        var response = await lease.Page.EvaluateAsync(Script, TimeSpan.FromSeconds(10));
        Assert.Equal(42, response.GetProperty("commands")[0].GetProperty("readValue").GetInt32());
        Assert.Empty(await HmiPreviewGuard.ReadBlockedAsync(lease.Page));
    }

    [BrowserFact]
    public async Task TamperedBuiltIns_CannotFakeTheReport()
    {
        await using var lease = await OpenAsync();
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":12,"commands":[{"symbol":"PLC1.MAIN.reported","writeValue":1}]}""", 12);
        await lease.Page.EvaluateAsync("""
            Array.prototype.slice = function () { return []; };
            Array.prototype.push = function () { return 0; };
            JSON.stringify = function () { return '{"mode":"block","blocked":[],"redirects":[],"counters":{"allowed":0,"blocked":0,"dropped":0}}'; };
            true
            """);
        await SendAsync(lease.Page, """{"requestType":"ReadWrite","id":13,"commands":[{"symbol":"PLC1.MAIN.afterTamper2","writeValue":1}]}""", 13);
        var report = await HmiPreviewGuard.ReadReportAsync(lease.Page);
        Assert.Equal(["PLC1.MAIN.reported", "PLC1.MAIN.afterTamper2"], report.Blocked.Select(b => b.Symbol));
    }
}
