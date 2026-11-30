using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

/// <summary>
/// Inputs the harvest parser, analyzer and overlay must survive: malformed or hostile JSON (the page decides what
/// the script returns), broken strings, degenerate geometry and very large pages.
/// </summary>
public class HmiLayoutHostileTests
{
    private static string Control(int index, string extra = "", string rect = """{"x":0,"y":0,"width":50,"height":40}""", string parent = "null") =>
        $$"""{"index":{{index}},"id":"C{{index}}","type":"TcHmi.Controls.Beckhoff.TcHmiButton","depth":1,"parent":{{parent}},"rect":{{rect}},"visible":true{{extra}}}""";

    private static string Page(params string[] controls) =>
        $$"""{"viewport":{"width":1024,"height":768},"controls":[{{string.Join(",", controls)}}]}""";

    [Fact]
    public void Parse_LoneSurrogateInText_DoesNotThrow()
    {
        // JSON.stringify escapes a lone surrogate (a text cut between the two halves of an emoji) as \udXXX, which
        // System.Text.Json refuses to turn into a string.
        var json = Page(Control(0, extra: ""","text":{"value":"Pump \ud83d","scrollWidth":10,"scrollHeight":10,"availableWidth":5,"availableHeight":10,"overflowX":5,"overflowY":0}"""));
        var page = HmiHarvest.ParsePage(json);
        Assert.StartsWith("Pump ", page.Controls[0].Text!.Value);
        Assert.DoesNotContain('\ud83d', page.Controls[0].Text!.Value);
    }

    [Fact]
    public void Parse_UnicodeTextRoundTrips()
    {
        var json = Page(Control(0, extra: ""","text":{"value":"Démarrer 🚀 \"quoted\" \\ €","scrollWidth":10,"scrollHeight":10,"availableWidth":5,"availableHeight":10,"overflowX":5,"overflowY":0}"""));
        var page = HmiHarvest.ParsePage(json);
        Assert.Equal("Démarrer 🚀 \"quoted\" \\ €", page.Controls[0].Text!.Value);
        Assert.Equal(page.Controls[0], HmiHarvest.ParsePage(HmiHarvest.ToJson(page)).Controls[0]);
    }

    [Fact]
    public void Parse_NonFiniteNumbersInStrings_AreIgnored()
    {
        var json = Page(Control(0, rect: """{"x":"NaN","y":"Infinity","width":"-Infinity","height":"1e400"}"""));
        var c = HmiHarvest.ParsePage(json).Controls[0];
        Assert.True(double.IsFinite(c.Bounds.X) && double.IsFinite(c.Bounds.Y) && double.IsFinite(c.Bounds.Width) && double.IsFinite(c.Bounds.Height));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1,2")]
    [InlineData("null")]
    public void Parse_MalformedJson_ThrowsAFormatOrJsonError(string json)
    {
        var e = Record.Exception(() => HmiHarvest.ParsePage(json));
        Assert.True(e is FormatException or JsonException, e?.GetType().Name);
    }

    [Fact]
    public void Parse_WrongTypedFields_FallBackToDefaults()
    {
        var json = Page("""{"index":"x","id":5,"type":null,"depth":"deep","parent":"p","rect":[1,2],"visible":"no","text":"t"}""", "42", "\"str\"");
        var page = HmiHarvest.ParsePage(json);
        Assert.Single(page.Controls);   // entries that are not objects are not controls
        Assert.Null(page.Controls[0].Id);
        Assert.Equal("", page.Controls[0].Type);
        HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport);
    }

    [Fact(Timeout = 5000)]
    public async Task Analyze_ParentCycle_Terminates()
    {
        // A control naming itself (or a later control) as its parent cannot come from the script, but Parse
        // accepts it; the ancestor walks must not loop.
        var json = Page(
            Control(0, rect: """{"x":0,"y":0,"width":2000,"height":40}""", parent: "1"),
            Control(1, rect: """{"x":0,"y":0,"width":2000,"height":40}""", parent: "0", extra: ""","scrollParent":1,"clipped":true,"visibleRect":{"x":0,"y":0,"width":1,"height":1},"clippedBy":1"""),
            Control(2, rect: """{"x":-50,"y":0,"width":2000,"height":40}""", parent: "2", extra: ""","scrollParent":2"""));
        var page = HmiHarvest.ParsePage(json);
        await Task.Run(() => HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport));
    }

    [Fact]
    public void Analyze_DuplicateIndexes_DoNotThrow()
    {
        var json = Page(Control(0), Control(0, rect: """{"x":10,"y":10,"width":5,"height":5}"""), Control(7, parent: "99"));
        var page = HmiHarvest.ParsePage(json);
        Assert.NotNull(HmiLayoutAnalyzer.Analyze(page.Controls, page.Viewport));
    }

    [Fact]
    public void Analyze_ThousandsOfStackedSiblings_StaysBoundedAndFast()
    {
        // A page whose layout collapsed: 3000 siblings at the same place. Pairwise that is 4.5 million overlaps;
        // the analyzer must not build them all just to drop all but 50.
        var b = LayoutBuilder.WithRoot(LayoutBuilder.Container);
        for (var i = 0; i < 3000; i++)
            b.Add("R" + i, LayoutBuilder.Rectangle, 10, 10, 100, 100);
        var watch = Stopwatch.StartNew();
        var findings = b.Analyze();
        watch.Stop();
        Assert.Equal(50, findings.Count(f => f.Code == HmiLayoutAnalyzer.Overlap));
        var capped = Assert.Single(findings, f => f.Code == HmiLayoutAnalyzer.FindingsCapped);
        Assert.Contains((3000L * 2999 / 2 - 50).ToString(System.Globalization.CultureInfo.InvariantCulture), capped.Message);
        Assert.True(watch.ElapsedMilliseconds < 5000, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Script_MasksPasswordInputs()
    {
        // TcHmiPasswordInput renders into the TcHmiInput template's input with type=password; its value must
        // never leave the page.
        Assert.Contains("'password'", HmiHarvest.Script);
    }

    [Fact]
    public void Script_CutsTextOnCodePoints()
    {
        Assert.Contains("toWellFormed", HmiHarvest.Script);
    }
}

// The timing case measures the overlay alone; next to the parallel test load it overran its budget, so this class
// runs on its own after the parallel collections.
[Collection(HmiTimingCollection.Name)]
[SupportedOSPlatform("windows")]
public class HmiLayoutOverlayHostileTests
{
    private static byte[] Png(int w, int h)
    {
        using var bmp = new System.Drawing.Bitmap(w, h);
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    [Fact]
    public void Draw_ExtremeAndNonFiniteBounds_DoNotThrow()
    {
        var b = LayoutBuilder.WithRoot();
        b.Add("Huge", LayoutBuilder.Rectangle, -1e12, -1e12, 4e12, 4e12);
        b.Add("Far", LayoutBuilder.Rectangle, 1e9, 1e9, 10, 10);
        b.Add("Nan", LayoutBuilder.Rectangle, double.NaN, 0, 10, 10);
        b.Add("Inf", LayoutBuilder.Rectangle, 0, 0, double.PositiveInfinity, 10);
        var findings = b.Analyze();
        var result = HmiLayoutOverlay.Draw(Png(200, 100), b.Controls, findings);
        Assert.Equal((200, 100), (result.Width, result.Height));
    }

    [Fact]
    public void Draw_ThousandsOfLabelsAtOnePoint_IsFast()
    {
        var b = LayoutBuilder.WithRoot(LayoutBuilder.Container);
        for (var i = 0; i < 5000; i++)
            b.Add("R" + i, LayoutBuilder.Rectangle, 10, 10, 100, 100);
        var watch = Stopwatch.StartNew();
        var result = HmiLayoutOverlay.Draw(Png(1024, 768), b.Controls, []);
        watch.Stop();
        Assert.Equal(5001, result.Items.Count);
        Assert.True(watch.ElapsedMilliseconds < 5000, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Draw_FindingWithUnknownIndex_IsIgnored()
    {
        var b = LayoutBuilder.WithRoot();
        var f = new HmiLayoutFinding("X", Hmi.Project.HmiIssueSeverity.Warning, ["nope"], [12345, -1], "m", default);
        var result = HmiLayoutOverlay.Draw(Png(50, 50), b.Controls, [f]);
        Assert.Single(result.Items);
    }

    [Fact]
    public void Draw_ConcurrentCalls_AreIndependent()
    {
        var b = LayoutBuilder.WithRoot();
        b.Add("A", LayoutBuilder.Button, 10, 10, 100, 40);
        var png = Png(300, 200);
        var results = Enumerable.Range(0, 16).AsParallel().Select(_ => HmiLayoutOverlay.Draw(png, b.Controls, b.Analyze())).ToList();
        Assert.All(results, r => Assert.Equal(results[0].Png, r.Png));
    }
}

/// <summary>Tests that measure time: run without other tests in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HmiTimingCollection
{
    public const string Name = "HMI timing";
}
