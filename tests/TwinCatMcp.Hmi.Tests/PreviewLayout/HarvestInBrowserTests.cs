using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Tests.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>Opt-in: TWINCAT_HMI_HARVEST_EDGE=1 runs the harvest script in headless Edge on a local test page (no server).</summary>
public sealed class HarvestEdgeFactAttribute : FactAttribute
{
    public const string Variable = "TWINCAT_HMI_HARVEST_EDGE";

    public HarvestEdgeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = $"Set {Variable}=1 to run the layout harvest in headless Edge on a local test page.";
        else if (!File.Exists(LayoutTestEdge.EdgePath))
            Skip = $"Edge not found at {LayoutTestEdge.EdgePath} (set {LayoutTestEdge.EdgeVariable}).";
    }
}

/// <summary>
/// Opt-in: TWINCAT_HMI_PREVIEW_ENDPOINT=http://127.0.0.1:&lt;port&gt; points at the engineering server of a
/// <b>scratch copy</b> whose ADS extension is read-only. Never the server of a project wired to a real PLC.
/// Optional: TWINCAT_HMI_PREVIEW_PAGES (comma-separated page paths, default Desktop.view plus the contents of the
/// project named by TWINCAT_HMI_CORPUS),
/// TWINCAT_HMI_PREVIEW_SIZE (default 1366x768), TWINCAT_HMI_LAYOUT_OUT (output folder).
/// </summary>
public sealed class HmiPreviewEndpointFactAttribute : FactAttribute
{
    public const string Variable = "TWINCAT_HMI_PREVIEW_ENDPOINT";

    public HmiPreviewEndpointFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable}=http://127.0.0.1:<port> (a scratch copy's engineering server, ADS read-only) to harvest real pages.";
        else if (!File.Exists(LayoutTestEdge.EdgePath))
            Skip = $"Edge not found at {LayoutTestEdge.EdgePath} (set {LayoutTestEdge.EdgeVariable}).";
    }
}

[SupportedOSPlatform("windows")]
public class HarvestInBrowserTests(ITestOutputHelper output)
{
    // The IDE's default engineering server port, which may serve a real project wired to a real PLC. Never previewed by tests.
    private const int ForbiddenPort = 3003;

    private static string OutputDirectory(string name) =>
        Directory.CreateDirectory(Environment.GetEnvironmentVariable("TWINCAT_HMI_LAYOUT_OUT") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Path.GetTempPath(), "TwinCatMcp-layout", name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))).FullName;

    // Snapshot of everything the harvest must leave alone: markup, input values and scroll positions.
    private const string PageState = """
        JSON.stringify({
          html: document.documentElement.outerHTML,
          inputs: Array.from(document.querySelectorAll('input,textarea')).map(i => i.value),
          scroll: Array.from(document.querySelectorAll('*')).filter(e => e.scrollTop || e.scrollLeft).map(e => [e.id, e.scrollTop, e.scrollLeft])
        })
        """;

    [HarvestEdgeFact]
    public async Task Harvest_SyntheticPage_MeasuresWithoutChangingIt()
    {
        var path = Path.Combine(LayoutCalibrationTests.FixtureDirectory(), "synthetic-page.html");
        await using var edge = await LayoutTestEdge.StartAsync(1024, 768);
        await edge.NavigateAsync(new Uri(path).AbsoluteUri, settleMs: 200);

        // 500 more controls, so the timing says something about a dense page.
        await edge.EvaluateAsync("""
            (() => {
              const bulk = document.getElementById('Bulk');
              for (let i = 0; i < 500; i++) {
                const d = document.createElement('div');
                d.id = 'Bulk.' + i;
                d.setAttribute('data-tchmi-type', 'TcHmi.Controls.Beckhoff.TcHmiImage');
                d.className = 'TcHmi_Controls_System_TcHmiControl';
                d.style.cssText = `left:${(i % 50) * 18}px;top:${Math.floor(i / 50) * 18}px;width:8px;height:8px;background:#88a`;
                bulk.appendChild(d);
              }
              return true;
            })()
            """);

        var before = (await edge.EvaluateAsync(PageState)).GetString();
        var raw = (await edge.EvaluateAsync(HmiHarvest.Script)).GetString()!;
        var after = (await edge.EvaluateAsync(PageState)).GetString();
        Assert.Equal(before, after);

        var page = HmiHarvest.ParsePage(raw);
        output.WriteLine($"{page.Controls.Count} controls harvested in {page.DurationMs} ms, {raw.Length} chars");
        Assert.Equal(page.ElementCount, page.Controls.Count);
        Assert.True(page.Controls.Count > 520);
        Assert.True(page.DurationMs < 1000, $"harvest took {page.DurationMs} ms");
        Assert.Equal((1024, 768), ((int)page.Viewport.Width, (int)page.Viewport.Height));

        HmiRenderedControl C(string id) => page.Controls.Single(c => c.Id == id);
        Assert.Equal(0, C("Desktop").Depth);
        Assert.Equal((1, "Desktop"), (C("BtnOk").Depth, C("BtnOk").ParentId));
        Assert.Equal(new HmiRect(10, 10, 100, 40), C("BtnOk").Bounds);
        Assert.Equal("OK", C("BtnOk").Text!.Value);
        Assert.Equal(0, C("BtnOk").Text!.OverflowX);
        Assert.True(C("BtnLong").Text!.OverflowX > 50, "button caption overflow");
        Assert.True(C("LabelWrap").Text!.OverflowY > 10, "wrapped textblock overflow");
        Assert.Equal(0, C("LabelWrap").Text!.OverflowX);
        Assert.True(C("LabelNoWrap").Text!.OverflowX > 20, "nowrap textblock overflow");
        Assert.Equal((0.0, 0.0), (C("LabelFits").Text!.OverflowX, C("LabelFits").Text!.OverflowY));
        Assert.Equal("1234567890.123456", C("Num").Text!.Value);
        Assert.True(C("Num").Text!.OverflowX > 10, "numeric input overflow");

        var inner = C("Host.Inner");
        Assert.True(inner.Clipped);
        Assert.Equal(C("Host").Index, inner.ParentIndex);
        Assert.Equal("Host", inner.ClippedById);
        Assert.Equal(40, inner.VisibleBounds!.Value.Width);
        Assert.True(C("Host.Deep").VisibleBounds!.Value.IsEmpty);

        Assert.Equal((false, "visibility"), (C("Hidden").Visible, C("Hidden").HiddenBy));
        Assert.Equal((false, "display"), (C("GoneChild").Visible, C("GoneChild").HiddenBy));
        Assert.Equal((false, "opacity"), (C("FadedChild").Visible, C("FadedChild").HiddenBy));
        Assert.True(C("Zero").Visible);
        Assert.Equal(0, C("Zero").Bounds.Width);
        Assert.True(C("Region").Scrolls);
        Assert.Equal(3, C("Region").ZIndex);
        Assert.Equal(C("Region").Index, C("RegionLow").ScrollParentIndex);
        Assert.False(C("RegionLow").Clipped);

        var findings = HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport);
        foreach (var f in findings)
            output.WriteLine($"{f.Code} {string.Join(" / ", f.ControlIds)}: {f.Message}");
        string[] Ids(string code) => [.. findings.Where(f => f.Code == code).SelectMany(f => f.ControlIds).Order()];
        Assert.Equal(["BtnLong", "LabelNoWrap", "LabelWrap", "Num"], Ids(HmiLayoutAnalyzer.TextOverflow));
        Assert.Equal(["Back", "Cross"], Ids(HmiLayoutAnalyzer.Overlap));
        Assert.Equal(["Host.Inner"], Ids(HmiLayoutAnalyzer.OutsideParent));
        Assert.Equal(["Host.Deep"], Ids(HmiLayoutAnalyzer.HiddenByClip));
        Assert.Equal(["Far"], Ids(HmiLayoutAnalyzer.OutsideViewport));
        Assert.Equal(["Zero"], Ids(HmiLayoutAnalyzer.ZeroSize));
        Assert.Equal(["BtnLong", "Num", "Small"], Ids(HmiLayoutAnalyzer.SmallTouchTarget));

        var overlay = HmiLayoutOverlay.Draw(await edge.ScreenshotAsync(), page.Controls, findings, page.Viewport.DevicePixelRatio);
        var dir = OutputDirectory("synthetic");
        File.WriteAllBytes(Path.Combine(dir, "synthetic.layout.png"), overlay.Png);
        File.WriteAllText(Path.Combine(dir, "synthetic.harvest.json"), raw);
        output.WriteLine("Overlay: " + Path.Combine(dir, "synthetic.layout.png"));
        Assert.Equal((1024, 768), (overlay.Width, overlay.Height));
    }

    [HmiPreviewEndpointFact]
    public async Task Harvest_ScratchServerPages()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(HmiPreviewEndpointFactAttribute.Variable)!.Trim().TrimEnd('/') + "/");
        if (!endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp)
            Assert.Fail($"Only a loopback http endpoint is accepted, not {endpoint}.");
        if (endpoint.Port == ForbiddenPort)
            Assert.Fail($"Port {ForbiddenPort} is the user's engineering server (real PLC); use the scratch copy's port.");

        var size = (Environment.GetEnvironmentVariable("TWINCAT_HMI_PREVIEW_SIZE") ?? "1366x768").Split('x');
        var (width, height) = (int.Parse(size[0], CultureInfo.InvariantCulture), int.Parse(size[1], CultureInfo.InvariantCulture));
        var pages = Environment.GetEnvironmentVariable("TWINCAT_HMI_PREVIEW_PAGES") is { Length: > 0 } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : HmiCorpus.Folders(HmiCorpus.Project14Variable) is [var corpus, ..]
                ? LayoutCalibrationTests.CorpusPages(corpus)
                : ["Desktop.view"];
        var dir = OutputDirectory("live");
        var summary = new StringBuilder();
        var harvested = 0;

        // The product browser and write guard: engineering.html renders nothing until the designer registration
        // (a CreateEvent call) has gone through, which a plain "no writeValue" filter would block.
        const string ready = "(typeof TcHmi !== 'undefined' && TcHmi.Server && TcHmi.Server.isWebsocketReady && TcHmi.Server.isWebsocketReady())"
            + " && document.querySelectorAll('[data-tchmi-type]').length > 0 ? document.querySelectorAll('[data-tchmi-type]').length : false";
        await using var browser = new HmiPreviewBrowser();
        foreach (var target in pages)
        {
            var url = new Uri(endpoint, "engineering.html?TargetPartial=" + Uri.EscapeDataString(target).Replace("%2F", "/")).AbsoluteUri;
            await using var lease = await browser.AcquirePageAsync(url, new PreviewViewport(width, height));
            var edge = lease.Page;
            await HmiPreviewGuard.InstallAsync(edge, new HmiPreviewGuardOptions());
            await edge.NavigateAsync(url, TimeSpan.FromSeconds(30));
            var wait = await edge.WaitForAsync(ready, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20));

            var raw = (await edge.EvaluateAsync(HmiHarvest.Script)).GetString()!;
            var page = HmiHarvest.ParsePage(raw);
            var findings = HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport);
            var overlay = HmiLayoutOverlay.Draw(await edge.CaptureScreenshotAsync(), page.Controls, findings, page.Viewport.DevicePixelRatio);
            var blocked = (await HmiPreviewGuard.ReadBlockedAsync(edge)).Count;

            var stem = target.Replace('/', '_').Replace('\\', '_');
            File.WriteAllText(Path.Combine(dir, stem + ".harvest.json"), raw);
            File.WriteAllBytes(Path.Combine(dir, stem + ".layout.png"), overlay.Png);
            File.WriteAllLines(Path.Combine(dir, stem + ".findings.txt"),
                findings.Select(f => $"{f.Code} [{f.Severity}] {string.Join(" / ", f.ControlIds)}: {f.Message}"));

            var line = $"{target}: {page.Controls.Count} controls ({page.Controls.Count(c => c.Visible)} visible, settled {wait.Satisfied}), "
                + $"{page.DurationMs} ms, blocked writes {blocked}; "
                + string.Join(", ", findings.GroupBy(f => f.Code).Select(g => $"{g.Key} {g.Count()}"));
            summary.AppendLine(line);
            output.WriteLine(line);
            if (page.Controls.Count > 0)
                harvested++;
            foreach (var request in edge.BlockedRequests)
                summary.AppendLine("refused request: " + request.Url);
        }
        File.WriteAllText(Path.Combine(dir, "summary.txt"), summary.ToString());
        output.WriteLine("Output: " + dir);
        Assert.True(harvested > 0, "No page rendered any control.");
    }
}
