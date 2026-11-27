using System.Text;
using TwinCatMcp.Source;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// Visualizations are edited in the file the IDE loads, so an edit must change only the edited value: these tests
/// use the real .TcVIS layout (CRLF, BOM, member lists keyed by CRC-32 ids) and compare bytes.
/// </summary>
public sealed class VisuDocumentTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "VisuDocumentTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    internal static string Id(string path) => VisuPropertyNames.IdOf(path) + "L";

    internal static string Member(string id, string value) =>
        "                    <o>\r\n" +
        $"                      <v n=\"Id\">{id}</v>\r\n" +
        $"                      {value}\r\n" +
        "                    </o>\r\n";

    internal static string Element(string identifier, string type, int elementId, string members, string children = "") =>
        "              <o>\r\n" +
        "                <a n=\"ConfiguredComplexInputs\" et=\"ComplexInput\" />\r\n" +
        (children.Length == 0
            ? "                <l n=\"Elements\" t=\"ArrayList\" />\r\n"
            : "                <l n=\"Elements\" t=\"ArrayList\">\r\n" + children + "                </l>\r\n") +
        "                <o n=\"VisualElemMemberList\" t=\"VisualElemMemberList\">\r\n" +
        "                  <l n=\"VisualElemMemberList\" t=\"VisualElemMemberCollection\" cet=\"VisualElemMember\">\r\n" +
        members +
        "                  </l>\r\n" +
        "                </o>\r\n" +
        $"                <v n=\"VisualElementTypeName\">\"{type}\"</v>\r\n" +
        $"                <v n=\"VisualElementIdentifier\">\"{identifier}\"</v>\r\n" +
        $"                <v n=\"VisualElementId\">{elementId}</v>\r\n" +
        "              </o>\r\n";

    private static readonly string Button = Element("ResetButton", "VisuFbElemButton", 2,
        Member(Id("m_StaticPosition.iX"), "<v n=\"Value\">592</v>") +
        Member(Id("m_StaticPosition.iWidth"), "<v n=\"Value\" t=\"Int16\">166</v>") +
        Member(Id("m_StaticTexts.pstText"), "<v n=\"Value\">\"Kuittaa stepperi\"</v>") +
        Member(Id("_pstTextId"), "<v n=\"Value\">\"22\"</v>") +
        Member(Id("pVariable"), "<v n=\"Value\">\"Paneeli.bReset\"</v>") +
        Member(Id("m_bShowFrame"), "<v n=\"Value\">true</v>") +
        Member("2341735680L", "<l n=\"Value\" t=\"ArrayList\" cet=\"NamedStyleColor\">\r\n" +
            "                        <o>\r\n" +
            "                          <v n=\"Color\">-65536</v>\r\n" +
            "                          <v n=\"CanonicalName\">\"Element-Alarm-Frame-Color\"</v>\r\n" +
            "                        </o>\r\n" +
            "                      </l>") +
        Member("438423234L", "<v n=\"Value\">4278190080U</v>"));

    private static readonly string Group = Element("Group1", "VisuFbElemGroup", 3,
        Member(Id("m_StaticPosition.iX"), "<v n=\"Value\">10</v>"),
        children: Element("InnerLabel", "VisuFbLabel", 4, Member(Id("m_StaticTexts.pstText"), "<v n=\"Value\">\"Nopeus\"</v>")));

    private static readonly string Visu =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
        "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4026.21\">\r\n" +
        "  <Visu Name=\"Main\" Id=\"{44fa80d7-1024-4ac2-b105-e811b9a8d47d}\">\r\n" +
        "    <XmlArchive>\r\n" +
        "      <Data>\r\n" +
        "        <o xml:space=\"preserve\" t=\"VisualObject\">\r\n" +
        "          <o n=\"VisualElemList\" t=\"VisualElemList\">\r\n" +
        "            <l n=\"VisualElementList\" t=\"VisualElemCollection\" cet=\"GenericVisualElem\">\r\n" +
        Button + Group +
        "            </l>\r\n" +
        "          </o>\r\n" +
        "        </o>\r\n" +
        "      </Data>\r\n" +
        "    </XmlArchive>\r\n" +
        "  </Visu>\r\n" +
        "</TcPlcObject>";

    private string Write(bool bom = true)
    {
        var path = Path.Combine(_dir, "Main.TcVIS");
        File.WriteAllText(path, Visu, new UTF8Encoding(bom));
        return path;
    }

    [Theory]
    [InlineData("m_StaticPosition.iX", 1649127785u)]
    [InlineData("m_StaticTexts.pstText", 390574330u)]
    public void PropertyIdsAreTheCrc32OfTheMemberPath(string path, uint id)
    {
        Assert.Equal(id, VisuPropertyNames.Crc32(path));
        Assert.Equal(path, VisuPropertyNames.NameOf(id));
    }

    [Fact]
    public void ReadsElementsGroupsAndNamedProperties()
    {
        var doc = VisuDocument.Load(Write());

        Assert.Equal("Main", doc.Name);
        Assert.Equal(["ResetButton", "Group1", "InnerLabel"], doc.Elements.Select(e => e.Identifier));
        Assert.Equal("Group1", doc.FindElement("InnerLabel").Parent?.Identifier);
        Assert.Same(doc.FindElement("ResetButton"), doc.FindElement("2"));

        var button = doc.FindElement("resetbutton");
        Assert.Equal("VisuFbElemButton", button.TypeName);
        Assert.Equal("Kuittaa stepperi", button.FindProperty("Text").Value);
        Assert.Equal("592", button.FindProperty("X").Value);
        Assert.Equal("4278190080", button.FindProperty("#438423234").Value);
        Assert.Equal("#FFFF0000 (Element-Alarm-Frame-Color)", button.FindProperty("2341735680").Value);
        Assert.False(button.FindProperty("2341735680").IsEditable);
        Assert.True(button.FindProperty("Variable").LooksLikeVariable);
        Assert.False(button.FindProperty("Text").LooksLikeVariable);
        Assert.Equal("Text", button.FindProperty("m_StaticTexts.pstText").Alias);
    }

    [Fact]
    public void UnchangedDocumentSavesByteForByte()
    {
        foreach (var bom in new[] { true, false })
        {
            var path = Write(bom);
            var original = File.ReadAllBytes(path);
            VisuDocument.Load(path).Save(path);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public void EditChangesOnlyTheEditedValuesAndKeepsTheirKind()
    {
        var path = Write();
        var doc = VisuDocument.Load(path);
        var button = doc.FindElement("ResetButton");
        button.FindProperty("Text").SetValue("Kuittaa \"stepperi\"");
        button.FindProperty("X").SetValue("600");
        button.FindProperty("Width").SetValue("170");
        button.FindProperty("#438423234").SetValue("0xFF00FF00");
        button.FindProperty("ShowFrame").SetValue("False");
        doc.FindElement("InnerLabel").FindProperty("Text").SetValue("Nopeus [m/s]");
        doc.Save(path);

        var expected = Visu
            .Replace("\"Kuittaa stepperi\"", "\"Kuittaa \"\"stepperi\"\"\"")
            .Replace(">592<", ">600<")
            .Replace(">166<", ">170<")
            .Replace("4278190080U", "4278255360U")
            .Replace(">true<", ">false<")
            .Replace("\"Nopeus\"", "\"Nopeus [m/s]\"");
        Assert.Equal(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(expected)), File.ReadAllBytes(path));
        Assert.Equal("Kuittaa \"stepperi\"", VisuDocument.Load(path).FindElement("ResetButton").FindProperty("Text").Value);
    }

    [Theory]
    [InlineData("X", "abc")]
    [InlineData("Width", "40000")]
    [InlineData("ShowFrame", "1")]
    [InlineData("#438423234", "-1")]
    public void RejectsValuesOfTheWrongKind(string property, string value)
    {
        var button = VisuDocument.Load(Write()).FindElement("ResetButton");
        Assert.Throws<ArgumentException>(() => button.FindProperty(property).SetValue(value));
    }

    [Fact]
    public void ListValuesAndUnknownNamesAreRefused()
    {
        var doc = VisuDocument.Load(Write());
        var button = doc.FindElement("ResetButton");
        Assert.Throws<InvalidOperationException>(() => button.FindProperty("2341735680").SetValue("#FF000000"));
        var missing = Assert.Throws<ArgumentException>(() => button.FindProperty("Tooltip"));
        Assert.Contains("Text", missing.Message);
        Assert.Throws<ArgumentException>(() => doc.FindElement("NoSuchElement"));
    }
}
