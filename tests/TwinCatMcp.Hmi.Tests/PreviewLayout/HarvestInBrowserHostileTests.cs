using System.Diagnostics;
using System.Runtime.Versioning;
using TwinCatMcp.Hmi.Preview;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// Opt-in (TWINCAT_HMI_HARVEST_EDGE=1): the harvest and the test browser under stress, on the local synthetic page
/// only (no server). Concurrent calls, a page far past the control cap, secrets and broken text in the page,
/// requests the guard must refuse, and Edge dying mid-session.
/// </summary>
[SupportedOSPlatform("windows")]
public class HarvestInBrowserHostileTests(ITestOutputHelper output)
{
    private static string SyntheticPage => new Uri(Path.Combine(LayoutCalibrationTests.FixtureDirectory(), "synthetic-page.html")).AbsoluteUri;

    [HarvestEdgeFact]
    public async Task Harvest_ConcurrentEvaluations_AllAgree()
    {
        await using var edge = await LayoutTestEdge.StartAsync(1024, 768);
        await edge.NavigateAsync(SyntheticPage, settleMs: 200);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => edge.EvaluateAsync(HmiHarvest.Script)));
        var pages = results.Select(r => HmiHarvest.ParsePage(r)).ToList();
        Assert.All(pages, p => Assert.Equal(pages[0].Controls, p.Controls));
    }

    [HarvestEdgeFact]
    public async Task Harvest_HugePage_IsCappedAndFast()
    {
        await using var edge = await LayoutTestEdge.StartAsync(1024, 768);
        await edge.NavigateAsync(SyntheticPage, settleMs: 200);
        await edge.EvaluateAsync("""
            (() => {
              const bulk = document.getElementById('Bulk');
              for (let i = 0; i < 6000; i++) {
                const d = document.createElement('div');
                d.id = 'Bulk.' + i;
                d.setAttribute('data-tchmi-type', 'TcHmi.Controls.Beckhoff.TcHmiTextblock');
                d.className = 'TcHmi_Controls_System_TcHmiControl';
                d.style.cssText = `left:${(i % 80) * 12}px;top:${Math.floor(i / 80) * 9}px;width:10px;height:8px;overflow:hidden`;
                d.innerHTML = '<div class="TcHmi_Controls_Beckhoff_TcHmiTextblock-template-text-container">' + i + '</div>';
                bulk.appendChild(d);
              }
              return true;
            })()
            """);
        var watch = Stopwatch.StartNew();
        var page = HmiHarvest.ParsePage(await edge.EvaluateAsync(HmiHarvest.Script));
        var findings = HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport);
        var overlay = HmiLayoutOverlay.Draw(await edge.ScreenshotAsync(), page.Controls, findings, page.Viewport.DevicePixelRatio);
        watch.Stop();
        output.WriteLine($"{page.ElementCount} elements, {page.Controls.Count} harvested in {page.DurationMs} ms; harvest+analyze+overlay {watch.ElapsedMilliseconds} ms; {findings.Count} findings");
        Assert.True(page.Truncated);
        Assert.Equal(5000, page.Controls.Count);
        Assert.True(page.ElementCount > 6000);
        Assert.True(page.DurationMs < 3000, $"harvest took {page.DurationMs} ms");
        Assert.All(findings.GroupBy(f => f.Code), g => Assert.True(g.Count() <= 51));
        Assert.Equal((1024, 768), (overlay.Width, overlay.Height));
    }

    [HarvestEdgeFact]
    public async Task Harvest_MasksPasswordsAndCutsTextOnCodePoints()
    {
        await using var edge = await LayoutTestEdge.StartAsync(1024, 768);
        await edge.NavigateAsync(SyntheticPage, settleMs: 200);
        await edge.EvaluateAsync("""
            (() => {
              const bulk = document.getElementById('Bulk');
              const pw = document.createElement('div');
              pw.id = 'Pw';
              pw.setAttribute('data-tchmi-type', 'TcHmi.Controls.Beckhoff.TcHmiPasswordInput');
              pw.className = 'TcHmi_Controls_System_TcHmiControl';
              pw.style.cssText = 'left:0;top:0;width:120px;height:30px';
              pw.innerHTML = '<div class="TcHmi_Controls_Beckhoff_TcHmiInput-template"><input class="TcHmi_Controls_Beckhoff_TcHmiInput-template-input" type="password"></div>';
              bulk.appendChild(pw);
              pw.querySelector('input').value = 'hunter2-secret';
              const tb = document.createElement('div');
              tb.id = 'Emoji';
              tb.setAttribute('data-tchmi-type', 'TcHmi.Controls.Beckhoff.TcHmiTextblock');
              tb.className = 'TcHmi_Controls_System_TcHmiControl';
              tb.style.cssText = 'left:0;top:40px;width:120px;height:30px;overflow:hidden';
              // 'a' then 300 emoji: a cut at 199 UTF-16 units would split one in half.
              tb.innerHTML = '<div class="TcHmi_Controls_Beckhoff_TcHmiTextblock-template-text-container">a' + '\u{1F680}'.repeat(300) + '\uD800 lone</div>';
              bulk.appendChild(tb);
              return true;
            })()
            """);
        var raw = (await edge.EvaluateAsync(HmiHarvest.Script)).GetString()!;
        Assert.DoesNotContain("hunter2", raw);
        var page = HmiHarvest.ParsePage(raw);
        var pw = page.Controls.Single(c => c.Id == "Pw");
        Assert.Equal("••••", pw.Text!.Value);
        var emoji = page.Controls.Single(c => c.Id == "Emoji").Text!.Value;
        Assert.EndsWith("…", emoji);
        Assert.Equal(200, emoji.EnumerateRunes().Count());
        Assert.DoesNotContain(System.Text.Rune.ReplacementChar, emoji.EnumerateRunes());   // no half emoji
        Assert.Equal(199, emoji.EnumerateRunes().Count(r => r.Value is 'a' or 0x1F680));
    }

    [HarvestEdgeFact]
    public async Task Guard_RefusesForeignRequestsAndSockets()
    {
        await using var edge = await LayoutTestEdge.StartAsync(1024, 768);
        await edge.NavigateAsync(SyntheticPage, settleMs: 200);
        // A host outside the allowed origin (none here; the page is a file). Never the user's port.
        var fetched = await edge.EvaluateAsync("""
            fetch('http://layout-test.invalid/probe').then(() => 'loaded', e => 'refused: ' + e.message)
            """);
        Assert.StartsWith("refused", fetched.GetString());
        Assert.Contains(edge.BlockedRequests, u => u.Contains("layout-test.invalid", StringComparison.Ordinal));

        var socket = await edge.EvaluateAsync("""
            (() => { try { new WebSocket('ws://127.0.0.1:9/'); return 'opened'; } catch (e) { return 'refused: ' + e.name; } })()
            """);
        Assert.Equal("refused: SecurityError", socket.GetString());

        await Assert.ThrowsAsync<InvalidOperationException>(() => edge.SendAsync("Input.dispatchMouseEvent"));
        await Assert.ThrowsAsync<ArgumentException>(() => LayoutTestEdge.StartAsync(100, 100, new Uri("http://127.0.0.1:3003")));
        await Assert.ThrowsAsync<ArgumentException>(() => LayoutTestEdge.StartAsync(100, 100, new Uri("http://example.com:8080")));
    }

    [HarvestEdgeFact]
    public async Task EdgeCrash_FailsFastAndCleansUp()
    {
        var edge = await LayoutTestEdge.StartAsync(800, 600);
        var profile = edge.ProfileDirectory;
        try
        {
            await edge.NavigateAsync(SyntheticPage, settleMs: 0);
            var pending = edge.EvaluateAsync("new Promise(r => setTimeout(() => r(1), 20000))");
            edge.Process.Kill(entireProcessTree: true);
            var watch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<Exception>(() => pending);
            await Assert.ThrowsAnyAsync<Exception>(() => edge.EvaluateAsync("1"));
            Assert.True(watch.ElapsedMilliseconds < 10000, $"took {watch.ElapsedMilliseconds} ms to notice");
        }
        finally
        {
            await edge.DisposeAsync();
        }
        Assert.False(Directory.Exists(profile), "profile folder left behind");
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe'");
        Assert.DoesNotContain(searcher.Get().Cast<System.Management.ManagementObject>(),
            p => p["CommandLine"] is string cl && cl.Contains(profile, StringComparison.OrdinalIgnoreCase));
    }
}
