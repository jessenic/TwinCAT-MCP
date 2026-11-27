using System.Runtime.Versioning;
using System.Text;
using TwinCatMcp.Source;
using static TwinCatMcp.Source.Tests.VisuDocumentTests;

namespace TwinCatMcp.Source.Tests;

[SupportedOSPlatform("windows")]
public sealed class VisuRendererTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "VisuRendererTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Position(int x, int y, int w, int h) =>
        Member(Id("m_StaticPosition.iX"), $"<v n=\"Value\">{x}</v>") + Member(Id("m_StaticPosition.iY"), $"<v n=\"Value\">{y}</v>") +
        Member(Id("m_StaticPosition.iWidth"), $"<v n=\"Value\">{w}</v>") + Member(Id("m_StaticPosition.iHeight"), $"<v n=\"Value\">{h}</v>");

    private static string Text(string text) => Member(Id("m_StaticTexts.pstText"), $"<v n=\"Value\">\"{text}\"</v>");

    private static string FontDescription(int size) => Member("3729828405L",
        "<l n=\"Value\" t=\"ArrayList\" cet=\"FontDescription\"><o><v n=\"FontStyle\">0</v><v n=\"ExplicitColor\">-16777216</v>" +
        $"<v n=\"FontName\">\"Arial\"</v><v n=\"FontSize\">{size}</v><v n=\"DoubleFontSize\" t=\"Double\">0</v>" +
        "<o n=\"NamedColor\" t=\"NamedStyleColor\"><v n=\"Color\">-1</v><v n=\"CanonicalName\">\"White\"</v></o></o></l>");

    private string Write(string elements)
    {
        var path = Path.Combine(_dir, "Main.TcVIS");
        File.WriteAllText(path,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<TcPlcObject><Visu Name=\"Main\" Id=\"{44fa80d7-1024-4ac2-b105-e811b9a8d47d}\"><XmlArchive><Data>" +
            "<o xml:space=\"preserve\" t=\"VisualObject\"><o n=\"VisualElemList\" t=\"VisualElemList\">" +
            "<l n=\"VisualElementList\" t=\"VisualElemCollection\" cet=\"GenericVisualElem\">\r\n" + elements +
            "</l></o></o></Data></XmlArchive></Visu></TcPlcObject>", new UTF8Encoding(true));
        return path;
    }

    [Fact]
    public void RendersImagesAndReportsTextThatDoesNotFitAndElementsOutsideTheDisplay()
    {
        var path = Write(
            Element("Fits", "VisuFbLabel", 1, Position(10, 10, 200, 30) + Text("OK") + FontDescription(16)) +
            Element("TooLong", "VisuFbElemButton", 2, Position(10, 50, 60, 30) + Text("A much longer button text") + FontDescription(21)) +
            Element("Group", "VisuFbGroup", 3, Position(100, 100, 50, 50),
                children: Element("Inner", "VisuFbLabel", 4, Position(5, 5, 40, 20) + Text("x"))) +
            Element("Outside", "VisuFbElemTextfield", 5, Position(290, 10, 50, 30) + Text("%d mm")));

        var result = VisuRenderer.Render(VisuDocument.Load(path), VisuProject.For(path), new VisuRenderOptions(Path.Combine(_dir, "out"), Width: 300, Height: 200));

        Assert.True(File.Exists(result.Image) && File.Exists(result.AnnotatedImage) && File.Exists(result.Report));
        using (var image = System.Drawing.Image.FromFile(result.Image))
            Assert.Equal((300, 200), (image.Width, image.Height));
        var items = result.Items.ToDictionary(i => i.Identifier);
        Assert.False(items["Fits"].TextOverflow);
        Assert.True(items["TooLong"].TextOverflow);
        Assert.Equal([105, 105, 40, 20], items["Inner"].Bounds);  // group children are relative to the group
        Assert.True(items["Outside"].OutsideCanvas);
        Assert.Equal("%d mm", items["Outside"].Text);
    }

    [Fact]
    public void SampleValuesReplaceFormats()
    {
        var path = Write(Element("Value", "VisuFbElemTextfield", 1, Position(0, 0, 100, 30) + Text("%.1f °C / %d%%")));
        var result = VisuRenderer.Render(VisuDocument.Load(path), VisuProject.For(path), new VisuRenderOptions(Path.Combine(_dir, "s"), SampleValues: true));
        Assert.Equal("123.0 °C / 123%", result.Items.Single().Text);
    }

    [Fact]
    public void FontDescriptionGivesSizeAndStyleColor()
    {
        var path = Write(Element("L", "VisuFbLabel", 1, Position(0, 0, 10, 10) + FontDescription(21)));
        var font = VisuDocument.Load(path).Elements.Single().Properties.Select(p => p.Font).Single(f => f is not null)!;
        Assert.Equal(("Arial", 21f, 0xFFFFFFFFu, "White"), (font.Name, font.Size, font.Argb, font.StyleColor));
    }
}
