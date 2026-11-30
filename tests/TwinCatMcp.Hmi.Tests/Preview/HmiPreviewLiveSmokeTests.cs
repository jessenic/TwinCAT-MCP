using System.Diagnostics;
using TwinCatMcp.Hmi.Preview;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Preview;

/// <summary>
/// Opt-in smoke test against a running engineering server: set TWINCAT_HMI_PREVIEW_ENDPOINT to its loopback
/// origin (for example a scratch copy's http://127.0.0.1:3004). Never point it at a server wired to a real PLC.
/// </summary>
public sealed class HmiPreviewLiveSmokeTests(ITestOutputHelper output)
{
    private const string EndpointVariable = "TWINCAT_HMI_PREVIEW_ENDPOINT";

    private const string ReadyExpression =
        "(typeof TcHmi !== 'undefined' && TcHmi.Server && TcHmi.Server.isWebsocketReady && TcHmi.Server.isWebsocketReady())"
        + " && document.querySelectorAll('[data-tchmi-type]').length > 0"
        + " ? document.querySelectorAll('[data-tchmi-type]').length : false";

    // engineering.html carries the server port it was generated for ("port": 3004 in its config). When the IDE has
    // since moved the server to another port, TcHmi dials the old one; point same-host sockets at the page's port.
    private const string SocketPortFix = """
        (function () {
          var Native = window.WebSocket;
          function Patched(url, protocols) {
            try {
              var u = new URL(url, location.href);
              if (u.hostname === location.hostname && u.port !== location.port) { u.port = location.port; url = u.toString(); }
            } catch (e) { }
            return protocols === undefined ? new Native(url) : new Native(url, protocols);
          }
          Patched.prototype = Native.prototype;
          Patched.CONNECTING = 0; Patched.OPEN = 1; Patched.CLOSING = 2; Patched.CLOSED = 3;
          window.WebSocket = Patched;
        })();
        """;

    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EndpointVariable)))
                Skip = $"Set {EndpointVariable} to a scratch engineering server origin to run the live preview smoke test.";
            else if (HmiPreviewBrowserTestEnvironment.BrowserPath is null)
                Skip = "No Microsoft Edge or Google Chrome is installed.";
        }
    }

    [LiveFact]
    public async Task DesktopView_RendersColdAndWarm()
    {
        var endpoint = Environment.GetEnvironmentVariable(EndpointVariable)!.TrimEnd('/');
        var origin = PreviewNetworkPolicy.GetPageOrigin(endpoint + "/");
        // 3003 is the IDE's default engineering server port, which may serve a real project wired to a real PLC: never preview it from a test.
        Assert.False(new Uri(origin).Port == 3003, "The live smoke test refuses port 3003.");
        var url = endpoint + "/engineering.html?TargetPartial=Desktop.view";
        var viewport = new PreviewViewport(1366, 768);

        await using var browser = new HmiPreviewBrowser();
        for (var run = 0; run < 3; run++)
        {
            var total = Stopwatch.StartNew();
            await using var lease = await browser.AcquirePageAsync(url, viewport);
            var acquired = total.Elapsed;
            await lease.Page.AddInitScriptAsync(SocketPortFix);
            var navigation = await lease.Page.NavigateAsync(url, TimeSpan.FromSeconds(30));
            var wait = await lease.Page.WaitForAsync(ReadyExpression, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20));
            var png = await lease.Page.CaptureScreenshotAsync();
            total.Stop();

            var blockedWrites = lease.Page.WebSocketFrames.Count(f => f.Sent && f.Payload.Contains("writeValue", StringComparison.Ordinal));
            output.WriteLine(
                $"run {run} ({(run == 0 ? "cold" : "warm")}): total {total.ElapsedMilliseconds} ms, acquire {acquired.TotalMilliseconds:0} ms"
                + $" (launch {browser.LastLaunchDuration?.TotalMilliseconds:0} ms), navigate {navigation.Elapsed.TotalMilliseconds:0} ms,"
                + $" settle {wait.Elapsed.TotalMilliseconds:0} ms, controls {wait.LastValue}, png {png.Length} bytes,"
                + $" console {lease.Page.ConsoleMessages.Count}, errors {lease.Page.PageErrors.Count}, failed {lease.Page.FailedRequests.Count},"
                + $" blocked {lease.Page.BlockedRequests.Count}, ws frames {lease.Page.WebSocketFrames.Count} (sent with writeValue: {blockedWrites})");
            foreach (var m in lease.Page.ConsoleMessages.Where(m => m.Level is "error" or "warning").Take(10))
                output.WriteLine($"  {m.Source}/{m.Level}: {m.Text}");
            foreach (var frame in lease.Page.WebSocketFrames.Where(f => f.Sent && f.Payload.Contains("writeValue", StringComparison.Ordinal)).Take(10))
            {
                var symbols = System.Text.RegularExpressions.Regex.Matches(frame.Payload, "\"symbol\"\\s*:\\s*\"([^\"]+)\"").Select(m => m.Groups[1].Value);
                output.WriteLine($"  sent with writeValue: {string.Join(", ", symbols)}");
            }
            foreach (var f in lease.Page.FailedRequests.Take(10))
                output.WriteLine($"  failed: {f.Status} {f.ErrorText} {f.Url}");
            foreach (var b in lease.Page.BlockedRequests.Take(10))
                output.WriteLine($"  blocked: {b.Url} ({b.Reason})");
            if (Environment.GetEnvironmentVariable("TWINCAT_HMI_PREVIEW_PNG") is { Length: > 0 } pngPath)
                await File.WriteAllBytesAsync(pngPath, png);

            Assert.True(wait.Satisfied, $"TcHmi did not settle: last value {wait.LastValue}");
            Assert.Equal((1366, 768), HmiPreviewBrowserTests.PngSize(png));
            Assert.True(wait.LastValue.GetInt32() > 0);
        }
    }
}
