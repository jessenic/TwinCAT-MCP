using System.Text.Json;
using TwinCatMcp.Hmi.Preview;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

public class HmiHarvestTests(ITestOutputHelper output)
{
    private static string Fixture(string name) => Path.Combine(LayoutCalibrationTests.FixtureDirectory(), name);

    public static IEnumerable<object[]> Fixtures => LayoutCalibrationTests.FixturePages.Select(p => new object[] { p.Fixture });

    private const string Sample = """
        {"version":1,"viewport":{"width":1280,"height":800,"devicePixelRatio":1.25},
         "document":{"scrollWidth":1300,"scrollHeight":800,"scrollX":0,"scrollY":12},
         "elementCount":3,"truncated":false,"durationMs":4.2,
         "controls":[
          {"index":0,"id":"Desktop","type":"TcHmi.Controls.System.TcHmiView","depth":0,"parent":null,"parentId":null,
           "rect":{"x":0,"y":-12,"width":1300,"height":800},"visible":true,"hiddenBy":null,"clipped":false,"visibleRect":null,
           "clippedBy":null,"clippedById":null,"scrolls":true,"scrollParent":null,"zIndex":null,"fontSize":12,"text":null},
          {"index":1,"id":"Start","type":"TcHmi.Controls.Beckhoff.TcHmiButton","depth":1,"parent":0,"parentId":"Desktop",
           "rect":{"x":10.5,"y":20,"width":60,"height":30},"visible":true,"hiddenBy":null,"clipped":true,
           "visibleRect":{"x":10.5,"y":20,"width":50,"height":30},"clippedBy":0,"clippedById":"Desktop","scrolls":false,
           "scrollParent":0,"zIndex":4,"fontSize":14,
           "text":{"value":"Démarrer","scrollWidth":70,"scrollHeight":16,"availableWidth":60,"availableHeight":30,"overflowX":10,"overflowY":0}},
          {"index":2,"id":null,"type":"TcHmi.Controls.Beckhoff.TcHmiImage","depth":1,"parent":0,"parentId":"Desktop",
           "rect":{"x":0,"y":0,"width":0,"height":0},"visible":false,"hiddenBy":"display","clipped":false,"visibleRect":null,
           "clippedBy":null,"clippedById":null,"scrolls":false,"scrollParent":0,"zIndex":null,"fontSize":null,"text":null}
         ]}
        """;

    [Fact]
    public void ParsePage_ReadsEveryField()
    {
        var page = HmiHarvest.ParsePage(Sample);
        Assert.Equal(new HmiViewport(1280, 800, 1.25, 1300, 800, 0, 12), page.Viewport);
        Assert.Equal(3, page.ElementCount);
        Assert.Equal(4.2, page.DurationMs);

        var start = page.Controls[1];
        Assert.Equal("Start", start.Id);
        Assert.Equal("TcHmiButton", start.ShortType);
        Assert.Equal((1, 0, "Desktop"), (start.Depth, start.ParentIndex, start.ParentId));
        Assert.Equal(new HmiRect(10.5, 20, 60, 30), start.Bounds);
        Assert.True(start.Clipped);
        Assert.Equal(new HmiRect(10.5, 20, 50, 30), start.VisibleBounds);
        Assert.Equal((0, "Desktop"), (start.ClippedByIndex!.Value, start.ClippedById));
        Assert.Equal((0, 4, 14.0), (start.ScrollParentIndex!.Value, start.ZIndex!.Value, start.FontSize!.Value));
        Assert.Equal(new HmiRenderedText("Démarrer", 70, 16, 60, 30, 10, 0), start.Text);

        var image = page.Controls[2];
        Assert.Null(image.Id);
        Assert.Equal("#2", image.DisplayId);
        Assert.False(image.Visible);
        Assert.Equal("display", image.HiddenBy);
        Assert.True(page.Controls[0].Scrolls);
    }

    [Fact]
    public void Parse_AcceptsObjectArrayOrCdpStringValue()
    {
        using var doc = JsonDocument.Parse(Sample);
        Assert.Equal(3, HmiHarvest.Parse(doc.RootElement).Count);
        Assert.Equal(3, HmiHarvest.Parse(doc.RootElement.GetProperty("controls")).Count);

        // Runtime.evaluate returns the script's JSON string as result.value.
        using var cdp = JsonDocument.Parse(JsonSerializer.Serialize(new { value = Sample }));
        Assert.Equal(3, HmiHarvest.Parse(cdp.RootElement.GetProperty("value")).Count);
        Assert.Equal(1280, HmiHarvest.ParsePage(cdp.RootElement.GetProperty("value")).Viewport.Width);
    }

    [Fact]
    public void Parse_RejectsWrongShapes()
    {
        using var doc = JsonDocument.Parse("""{"viewport":{}}""");
        Assert.Throws<FormatException>(() => HmiHarvest.Parse(doc.RootElement));
        using var number = JsonDocument.Parse("42");
        Assert.Throws<FormatException>(() => HmiHarvest.ParsePage(number.RootElement));
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Fixture_RoundTripsThroughToJson(string fixture)
    {
        var json = File.ReadAllText(Fixture(fixture));
        var page = HmiHarvest.ParsePage(json);
        Assert.NotEmpty(page.Controls);
        Assert.All(page.Controls.Select((c, i) => (c, i)), x => Assert.Equal(x.i, x.c.Index));
        Assert.All(page.Controls.Where(c => c.ParentIndex is not null), c => Assert.True(c.ParentIndex < c.Index));

        var again = HmiHarvest.ParsePage(HmiHarvest.ToJson(page));
        Assert.Equal(page.Viewport, again.Viewport);
        Assert.Equal(page.Controls.Count, again.Controls.Count);
        for (var i = 0; i < page.Controls.Count; i++)
            Assert.Equal(page.Controls[i], again.Controls[i]);
        Assert.Equal(HmiHarvest.ToJson(page), HmiHarvest.ToJson(again));
    }

    /// <summary>
    /// The fixtures are the synthetic pages of SyntheticLayoutPages. These counts are the calibrated
    /// baseline: a change to the analyzer that moves them should be a deliberate one.
    /// </summary>
    [Theory]
    [InlineData("start-view.harvest.json", 95, "TEXT_OVERFLOW 2, SMALL_TOUCH_TARGET 1")]
    [InlineData("settings-page.harvest.json", 106, "TEXT_OVERFLOW 1, SMALL_TOUCH_TARGET 4")]
    [InlineData("motor-overview.harvest.json", 846, "TEXT_OVERFLOW 11, ZERO_SIZE 2, SMALL_TOUCH_TARGET 6, HIDDEN_BY_CLIP 1")]
    public void Fixture_FindingCountsStayCalibrated(string fixture, int visible, string expected)
    {
        var page = HmiHarvest.ParsePage(File.ReadAllText(Fixture(fixture)));
        var findings = HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport);
        foreach (var f in findings)
            output.WriteLine($"{f.Code} {string.Join(" / ", f.ControlIds)}: {f.Message}");
        Assert.Equal(visible, page.Controls.Count(c => c.Visible));
        Assert.Equal(expected, string.Join(", ", findings.GroupBy(f => f.Code).Select(g => $"{g.Key} {g.Count()}")));
    }

    [Fact]
    public void Script_IsOneReadOnlyExpression()
    {
        var script = HmiHarvest.Script.Trim();
        Assert.StartsWith("(() => {", script);
        Assert.EndsWith("})()", script);
        // Reads only: nothing that writes the DOM, styles, storage or the network.
        foreach (var write in new[] { "appendChild", "removeChild", "setAttribute", "removeAttribute", ".innerHTML", "classList", ".style.", "insertBefore", "localStorage", "fetch(", "XMLHttpRequest", "WebSocket", "TcHmi.", "scrollTo", "focus(" })
            Assert.DoesNotContain(write, script);
    }
}
