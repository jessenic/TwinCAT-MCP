using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using TwinCatMcp.Hmi.Preview;
using static TwinCatMcp.Hmi.Tests.PreviewLayout.LayoutBuilder;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

[SupportedOSPlatform("windows")]
public class HmiLayoutOverlayTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static byte[] Screenshot(int width, int height)
    {
        using var bitmap = new Bitmap(width, height);
        using (var g = Graphics.FromImage(bitmap))
            g.Clear(Color.White);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static LayoutBuilder Page()
    {
        var page = WithRoot(width: 320, height: 200);
        page.Viewport = new HmiViewport(320, 200);
        page.Add("Start", Button, 10, 10, 100, 40, text: Text("Start", 30, 100));
        page.Add("Long", Button, 120, 10, 60, 40, text: Text("Much too long", 120, 60));
        page.Add("Hidden", Button, 10, 60, 60, 40, visible: false);
        page.Add("Flat", ImageType, 10, 110, 0, 10);
        return page;
    }

    [Fact]
    public void Draw_ReturnsPngOfInputSizeWithNumberedItems()
    {
        var page = Page();
        var findings = page.Analyze();
        var result = HmiLayoutOverlay.Draw(Screenshot(320, 200), page.Controls, findings);

        Assert.Equal(PngSignature, result.Png.Take(8));
        using (var image = Image.FromStream(new MemoryStream(result.Png)))
            Assert.Equal((320, 200), (image.Width, image.Height));
        Assert.Equal((320, 200), (result.Width, result.Height));

        // Visible, non-empty controls only, numbered in document order.
        Assert.Equal(["Root", "Start", "Long"], result.Items.Select(i => i.Id));
        Assert.Equal([1, 2, 3], result.Items.Select(i => i.Number));
        Assert.Equal([120, 10, 60, 40], result.Items[2].Bounds);
        Assert.Equal("TcHmiButton", result.Items[2].Type);
        Assert.Equal([HmiLayoutAnalyzer.TextOverflow], result.Items[2].Codes);
        Assert.Empty(result.Items[1].Codes);
    }

    [Fact]
    public void Draw_OutlinesFindingsInRedAndOthersInBlue()
    {
        var page = Page();
        var result = HmiLayoutOverlay.Draw(Screenshot(320, 200), page.Controls, page.Analyze());
        using var bitmap = new Bitmap(new MemoryStream(result.Png));

        // Bottom edge of "Long" (red, 2 px) and of "Start" (blue dashes): sample along the edge.
        var red = Enumerable.Range(130, 40).Select(x => bitmap.GetPixel(x, 50)).Count(c => c.R > 180 && c.G < 90 && c.B < 90);
        var blue = Enumerable.Range(20, 80).Select(x => bitmap.GetPixel(x, 50)).Count(c => c.B > 150 && c.R < 100);
        Assert.True(red > 30, $"red pixels on the finding's outline: {red}");
        Assert.True(blue > 20, $"blue pixels on the plain outline: {blue}");
    }

    [Fact]
    public void Draw_ScalesCssPixelsToDevicePixels()
    {
        var page = Page();
        var result = HmiLayoutOverlay.Draw(Screenshot(640, 400), page.Controls, page.Analyze(), deviceScale: 2);
        Assert.Equal((640, 400), (result.Width, result.Height));
        using var bitmap = new Bitmap(new MemoryStream(result.Png));
        var red = Enumerable.Range(260, 80).Select(x => bitmap.GetPixel(x, 100)).Count(c => c.R > 180 && c.G < 90 && c.B < 90);
        Assert.True(red > 50, $"red pixels on the scaled outline: {red}");
        Assert.Equal([120, 10, 60, 40], result.Items[2].Bounds);   // items stay in CSS pixels
    }

    [Fact]
    public void Draw_RejectsBadScaleAndNonImages()
    {
        var page = Page();
        Assert.Throws<ArgumentException>(() => HmiLayoutOverlay.Draw(Screenshot(10, 10), page.Controls, [], 0));
        Assert.ThrowsAny<Exception>(() => HmiLayoutOverlay.Draw([1, 2, 3], page.Controls, []));
    }

    [Fact]
    public void Draw_HandlesAFullFixturePage()
    {
        var harvest = HmiHarvest.ParsePage(File.ReadAllText(Path.Combine(LayoutCalibrationTests.FixtureDirectory(), "motor-overview.harvest.json")));
        var findings = HmiLayoutAnalyzer.Analyze(harvest.Controls, harvest.Viewport);
        var result = HmiLayoutOverlay.Draw(Screenshot(1366, 768), harvest.Controls, findings);
        Assert.Equal(harvest.Controls.Count(c => c.Visible && !c.Bounds.IsEmpty), result.Items.Count);
        var drawable = harvest.Controls.Where(c => c.Visible && !c.Bounds.IsEmpty).Select(c => c.Index).ToHashSet();
        Assert.Equal(findings.SelectMany(f => f.ControlIndexes).Where(drawable.Contains).Distinct().Count(), result.Items.Count(i => i.Codes.Count > 0));
    }
}
