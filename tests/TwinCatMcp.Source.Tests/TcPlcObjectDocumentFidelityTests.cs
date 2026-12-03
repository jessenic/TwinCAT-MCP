using System.Text;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// File fidelity of <see cref="TcPlcObjectDocument"/>: split CDATA is read and written whole, an unmodified load and
/// save gives the same bytes (BOM or not, CRLF or LF), and a write changes only the element it addresses.
/// </summary>
public sealed class TcPlcObjectDocumentFidelityTests : IDisposable
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), $"twincat-mcp-fidelity-{Guid.NewGuid():N}");

    public TcPlcObjectDocumentFidelityTests() => Directory.CreateDirectory(_workDir);

    public void Dispose()
    {
        if (Directory.Exists(_workDir))
            Directory.Delete(_workDir, recursive: true);
    }

    // A function block with an action, a method and a property with Get and Set, written with "\n"; the line end is
    // replaced per test. The body of ACT_Reset holds a character reference and a raw lone LF in a CRLF file.
    private const string FbTemplate =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4024.12\">\n" +
        "  <POU Name=\"FB_Sample\" Id=\"{0a1b2c3d-0000-4000-8000-000000000001}\" SpecialFunc=\"None\">\n" +
        "    <Declaration><![CDATA[FUNCTION_BLOCK FB_Sample\nVAR\n\taValues : ARRAY[0..3] OF INT;\n\tbStart : BOOL;\nEND_VAR\n]]></Declaration>\n" +
        "    <Implementation>\n" +
        "      <ST><![CDATA[IF bStart THEN\n\taValues[0] := 1;\nEND_IF\n]]></ST>\n" +
        "    </Implementation>\n" +
        "    <Action Name=\"ACT_Reset\" Id=\"{0a1b2c3d-0000-4000-8000-000000000002}\">\n" +
        "      <Implementation>\n" +
        "        <ST><![CDATA[bStart := FALSE;\n]]>&#xD;<![CDATA[(* second part *)]]></ST>\n" +
        "      </Implementation>\n" +
        "    </Action>\n" +
        "    <Method Name=\"M_Calc\" Id=\"{0a1b2c3d-0000-4000-8000-000000000003}\">\n" +
        "      <Declaration><![CDATA[METHOD M_Calc : INT\nVAR_INPUT\n\tnIn : INT;\nEND_VAR\n]]></Declaration>\n" +
        "      <Implementation>\n" +
        "        <ST><![CDATA[M_Calc := nIn * 2;\n]]></ST>\n" +
        "      </Implementation>\n" +
        "    </Method>\n" +
        "    <Property Name=\"P_Value\" Id=\"{0a1b2c3d-0000-4000-8000-000000000004}\">\n" +
        "      <Declaration><![CDATA[PROPERTY P_Value : INT]]></Declaration>\n" +
        "      <Get Name=\"Get\" Id=\"{0a1b2c3d-0000-4000-8000-000000000005}\">\n" +
        "        <Declaration><![CDATA[VAR\nEND_VAR\n]]></Declaration>\n" +
        "        <Implementation>\n" +
        "          <ST><![CDATA[P_Value := aValues[0];\n]]></ST>\n" +
        "        </Implementation>\n" +
        "      </Get>\n" +
        "    </Property>\n" +
        "    <LineIds Name=\"FB_Sample\">\n" +
        "      <LineId Id=\"2\" Count=\"1\" />\n" +
        "    </LineIds>\n" +
        "  </POU>\n" +
        "</TcPlcObject>\n";

    // Text containing "]]>" is stored as two CDATA sections; an XML writer splits it this way.
    private const string SplitCDataPou =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
        "<TcPlcObject Version=\"1.1.0.1\">\r\n" +
        "  <POU Name=\"PRG_Main\" Id=\"{0a1b2c3d-0000-4000-8000-000000000010}\" SpecialFunc=\"None\">\r\n" +
        "    <Declaration><![CDATA[PROGRAM PRG_Main\r\nVAR\r\n\taGrid : ARRAY[0..1, 0..1] OF INT;\r\n\tbHigh : BOOL := aGrid[0, aIdx[1]]]]><![CDATA[> 0;\r\nEND_VAR\r\n]]></Declaration>\r\n" +
        "    <Implementation>\r\n" +
        "      <ST><![CDATA[bHigh := aGrid[0, aIdx[1]]]]><![CDATA[> 5;\r\nbLow := NOT bHigh;\r\n]]></ST>\r\n" +
        "    </Implementation>\r\n" +
        "  </POU>\r\n" +
        "</TcPlcObject>\r\n";

    private string Write(string name, string text, bool bom)
    {
        var path = Path.Combine(_workDir, name);
        var body = new UTF8Encoding(false).GetBytes(text);
        File.WriteAllBytes(path, bom ? [.. Bom, .. body] : body);
        return path;
    }

    private static string Fb(string lineEnd) => FbTemplate.Replace("\n", lineEnd);

    [Fact]
    public void Split_cdata_is_read_as_one_text()
    {
        var doc = TcPlcObjectDocument.Load(Write("PRG_Main.TcPOU", SplitCDataPou, bom: false));

        Assert.Contains("bHigh : BOOL := aGrid[0, aIdx[1]]> 0;\nEND_VAR", doc.GetDeclarationText());
        Assert.Equal("bHigh := aGrid[0, aIdx[1]]> 5;\nbLow := NOT bHigh;\n", doc.GetImplementationText());
    }

    [Fact]
    public void Split_cdata_is_replaced_whole_and_text_with_the_terminator_is_split_on_write()
    {
        var path = Write("PRG_Main.TcPOU", SplitCDataPou, bom: false);
        var doc = TcPlcObjectDocument.Load(path);

        doc.SetImplementationText("nOut := aGrid[1, aIdx[0]]> 0;\r\n");
        doc.SetDeclarationText("PROGRAM PRG_Main\r\nVAR\r\n\tnOut : INT;\r\nEND_VAR\r\n");
        doc.Save();

        var text = File.ReadAllText(path);
        Assert.Contains("<ST><![CDATA[nOut := aGrid[1, aIdx[0]]]]><![CDATA[> 0;\r\n]]></ST>", text);
        Assert.DoesNotContain("bLow", text);        // the old tail of the body is gone
        Assert.DoesNotContain("bHigh", text);       // and so is the old tail of the declaration
        var reloaded = TcPlcObjectDocument.Load(path);
        Assert.Equal("nOut := aGrid[1, aIdx[0]]> 0;\n", reloaded.GetImplementationText());
        Assert.Equal("PROGRAM PRG_Main\nVAR\n\tnOut : INT;\nEND_VAR\n", reloaded.GetDeclarationText());
    }

    [Fact]
    public void Plc_object_file_reads_split_cdata_whole()
    {
        var member = PlcObjectFile.Find(Write("PRG_Main.TcPOU", SplitCDataPou, bom: false), ["PRG_Main"])!;

        Assert.Contains("aIdx[1]]> 0;", member.Declaration);
        Assert.Contains("aIdx[1]]> 5;\nbLow", member.Implementation);
    }

    [Theory]
    [InlineData("\r\n", false)]
    [InlineData("\r\n", true)]
    [InlineData("\n", false)]
    [InlineData("\n", true)]
    public void Unmodified_load_and_save_is_byte_identical(string lineEnd, bool bom)
    {
        var path = Write("FB_Sample.TcPOU", Fb(lineEnd), bom);
        var before = File.ReadAllBytes(path);

        var doc = TcPlcObjectDocument.Load(path);
        Assert.Equal(bom, doc.HasByteOrderMark);
        Assert.Equal(lineEnd, doc.LineEnding);
        Assert.False(doc.IsModified);
        doc.Save();

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_workDir));     // no temporary file is left behind
    }

    [Theory]
    [InlineData("\r\n", false)]
    [InlineData("\r\n", true)]
    [InlineData("\n", false)]
    [InlineData("\n", true)]
    public void A_member_write_keeps_every_other_byte(string lineEnd, bool bom)
    {
        var path = Write("FB_Sample.TcPOU", Fb(lineEnd), bom);
        var before = File.ReadAllText(path);
        var beforeBytes = File.ReadAllBytes(path);

        var doc = TcPlcObjectDocument.Load(path);
        doc.SetImplementationText("M_Calc := nIn * 3;\r\n", ["M_Calc"]);
        doc.Save();

        var afterBytes = File.ReadAllBytes(path);
        Assert.Equal(bom, afterBytes.AsSpan().StartsWith(Bom));
        var after = File.ReadAllText(path);

        const string oldBody = "<![CDATA[M_Calc := nIn * 2;";
        var at = before.IndexOf(oldBody, StringComparison.Ordinal);
        var oldEnd = before.IndexOf("]]>", at, StringComparison.Ordinal) + 3;
        var newEnd = after.IndexOf("]]>", at, StringComparison.Ordinal) + 3;
        Assert.Equal(before[..at], after[..at]);                      // everything before the method body
        Assert.Equal(before[oldEnd..], after[newEnd..]);              // and everything after it, byte for byte
        Assert.Equal($"<![CDATA[M_Calc := nIn * 3;{lineEnd}]]>", after[at..newEnd]);  // the new text uses the file's line end
        Assert.NotEqual(beforeBytes, afterBytes);

        var reloaded = TcPlcObjectDocument.Load(path);
        Assert.Equal("M_Calc := nIn * 3;\n", reloaded.GetImplementationText(["M_Calc"]));
        Assert.Equal("bStart := FALSE;\n\r(* second part *)", reloaded.GetImplementationText(["ACT_Reset"]));
        Assert.Equal("P_Value := aValues[0];\n", reloaded.GetImplementationText(["P_Value", "Get"]));
    }

    [Fact]
    public void Character_references_and_a_lone_lf_outside_the_edit_survive()
    {
        // CRLF file; the action body has a character reference and the get accessor a raw lone LF.
        var text = Fb("\r\n").Replace("P_Value := aValues[0];\r\n", "P_Value := aValues[0];\n");
        var path = Write("FB_Sample.TcPOU", text, bom: true);

        var doc = TcPlcObjectDocument.Load(path);
        Assert.Equal("\r\n", doc.LineEnding);
        doc.SetDeclarationText("FUNCTION_BLOCK FB_Sample\nVAR\n\tbStart : BOOL;\nEND_VAR\n");
        doc.Save();

        var after = Encoding.UTF8.GetString(File.ReadAllBytes(path));
        Assert.Contains("]]>&#xD;<![CDATA[(* second part *)]]>", after);
        Assert.Contains("<![CDATA[P_Value := aValues[0];\n]]>", after);
        Assert.Contains("<![CDATA[FUNCTION_BLOCK FB_Sample\r\nVAR\r\n\tbStart : BOOL;\r\nEND_VAR\r\n]]>", after);
    }

    [Fact]
    public void An_empty_declaration_element_gets_content()
    {
        var text = SplitCDataPou.Replace(
            SplitCDataPou[SplitCDataPou.IndexOf("<Declaration>", StringComparison.Ordinal)..(SplitCDataPou.IndexOf("</Declaration>", StringComparison.Ordinal) + 14)],
            "<Declaration />");
        var path = Write("PRG_Main.TcPOU", text, bom: false);
        var doc = TcPlcObjectDocument.Load(path);
        Assert.Equal("", doc.GetDeclarationText());

        doc.SetDeclarationText("PROGRAM PRG_Main\r\n");
        doc.Save();

        Assert.Contains("<Declaration><![CDATA[PROGRAM PRG_Main\r\n]]></Declaration>", File.ReadAllText(path));
    }

    [Fact]
    public void Graphical_body_is_returned_as_stored()
    {
        const string body = "<NWL>\r\n        <XmlArchive><Data><o xml:space=\"preserve\" t=\"NWLImplementationObject\"><v n=\"Comment\">\"line1\nline2&#xD;\"</v></o></Data></XmlArchive>\r\n      </NWL>";
        var text = SplitCDataPou.Replace(
            SplitCDataPou[SplitCDataPou.IndexOf("<ST>", StringComparison.Ordinal)..(SplitCDataPou.IndexOf("</ST>", StringComparison.Ordinal) + 5)], body);
        var doc = TcPlcObjectDocument.Load(Write("PRG_Main.TcPOU", text, bom: false));

        Assert.Equal(body, doc.GetGraphicalImplementationXml());
        Assert.Null(doc.GetImplementationText());
    }

    [Fact]
    public void Unknown_member_is_reported()
    {
        var doc = TcPlcObjectDocument.Load(Write("FB_Sample.TcPOU", Fb("\r\n"), bom: false));

        var ex = Assert.Throws<InvalidDataException>(() => doc.GetDeclarationText(["M_Missing"]));
        Assert.Contains("M_Missing", ex.Message);
    }

    [Fact]
    public void Single_quoted_attributes_are_read()
    {
        var text = Fb("\r\n").Replace("Name=\"FB_Sample\" Id=\"{0a1b2c3d-0000-4000-8000-000000000001}\"", "Name='FB_Sample' Id='{0a1b2c3d-0000-4000-8000-000000000001}'");
        var path = Write("FB_Sample.TcPOU", text, bom: false);
        var doc = TcPlcObjectDocument.Load(path);

        Assert.Equal("FB_Sample", doc.Name);
        doc.SetImplementationText("bStart := TRUE;\r\n");
        doc.Save();
        Assert.Contains("Name='FB_Sample'", File.ReadAllText(path));
    }
}
