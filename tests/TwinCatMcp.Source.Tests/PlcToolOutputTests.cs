using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>What the code read tools return: JSON escaping, body hash and sizes, the inline limit.</summary>
public sealed class PlcToolOutputTests
{
    /// <summary>The validator fixture laid out the way TwinCAT stores a body: indented, CRLF.</summary>
    private static string Indented(string body)
    {
        var root = XElement.Parse(body);
        return root.ToString(SaveOptions.None).Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
    }

    [Fact]
    public void Graphical_xml_in_a_tool_result_stays_within_1_2_times_its_length()
    {
        foreach (var body in new[] { NwlValidatorTests.Base(), Indented(NwlValidatorTests.Base()) })
        {
            var json = PlcToolJson.Serialize(new { Implementation = body });
            var encoded = json.Length - """{"Implementation":""}""".Length;
            Assert.True(encoded <= body.Length * 1.2, $"{encoded} characters in JSON for {body.Length} characters of XML");
            Assert.Contains("<NWL>", json);
            Assert.Equal(body, JsonDocument.Parse(json).RootElement.GetProperty("Implementation").GetString());

            // The default encoder is what this replaces: far above the limit.
            Assert.True(JsonSerializer.Serialize(new { Implementation = body }).Length > body.Length * 1.4);
        }
    }

    [Fact]
    public void Relaxed_json_still_escapes_what_json_requires()
    {
        var text = "a\"b\\c\r\n\t\u0001</script>" + (char)0x2028 + "&<>'é";
        var json = PlcToolJson.Serialize(new { Text = text });
        Assert.DoesNotContain('\r', json);
        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\u0001', json);
        Assert.Contains("\\\"", json);
        Assert.Contains("\\\\", json);
        Assert.Equal(text, JsonDocument.Parse(json).RootElement.GetProperty("Text").GetString());
    }

    [Fact]
    public void Body_info_hashes_the_canonical_form_and_lists_the_networks()
    {
        var body = NwlValidatorTests.Base();
        var info = GraphicalBodyInfo.Of(body)!;
        Assert.Equal(PlcCodeComparison.Sha256(GraphicalXml.Canonical(body)), info.BodyHash);
        Assert.Equal(body.Length, info.BodyChars);
        Assert.Equal(GraphicalXml.Minify(body).Length, info.MinifiedChars);
        Assert.Equal(3, info.NetworkCount);
        Assert.Equal(new[] { "Interlock", "Delay", "Shared" }, info.Networks!.Select(n => n.Title));
        Assert.Equal(new[] { 1, 2, 3 }, info.Networks!.Select(n => n.Index));
        Assert.All(info.Networks!, n => Assert.Matches("^[0-9a-f]{16}$", n.Hash));
        Assert.All(info.Networks!, n => Assert.NotNull(n.Id));
        Assert.Equal(info.Networks!.Count, info.Networks!.Select(n => n.Hash).Distinct().Count());

        // Layout does not change the hashes; a changed value does, in its own network only.
        var indented = GraphicalBodyInfo.Of(Indented(body))!;
        Assert.Equal(info.BodyHash, indented.BodyHash);
        Assert.Equal(info.Networks!.Select(n => n.Hash), indented.Networks!.Select(n => n.Hash));
        Assert.True(indented.BodyChars > info.BodyChars);

        var changed = GraphicalBodyInfo.Of(body.Replace("\"bD\"", "\"bE\""))!;
        Assert.NotEqual(info.BodyHash, changed.BodyHash);
        Assert.Equal(info.Networks!.Take(2).Select(n => n.Hash), changed.Networks!.Take(2).Select(n => n.Hash));
        Assert.NotEqual(info.Networks![2].Hash, changed.Networks![2].Hash);
    }

    [Fact]
    public void Network_hash_does_not_depend_on_list_typing()
    {
        var body = NwlValidatorTests.Base();
        var root = GraphicalXml.Parse(body);
        var list = root.Descendants("l2").First(l => (string?)l.Attribute("n") == "NetworkList");
        var cet = (string)list.Attribute("cet")!;
        var before = list.Elements("o").Select(GraphicalBodyInfo.NetworkHash).ToList();
        list.Attribute("cet")!.Remove();
        foreach (var network in list.Elements("o"))
            network.SetAttributeValue("t", cet);
        Assert.Equal(before, list.Elements("o").Select(GraphicalBodyInfo.NetworkHash));
    }

    [Fact]
    public void Body_info_is_null_for_st_and_broken_xml()
    {
        Assert.Null(GraphicalBodyInfo.Of("x := 1;"));
        Assert.Null(GraphicalBodyInfo.Of("<NWL><XmlArchive>"));
        Assert.Null(GraphicalBodyInfo.Of(null));
    }

    /// <summary>An FBD body above the inline limit: many copies of one network.</summary>
    private static string LargeBody()
    {
        var networks = Enumerable.Range(1, 120).Select(i => Network(Assign($"bOut{i}", Box("AND", Operand($"bIn{i}a") + Operand($"bIn{i}b"), inputFlags: [0, 0], id: $"{i}L")), $"N{i}"));
        var body = Indented(Nwl([.. networks]));
        Assert.True(body.Length > PlcCodeOutput.InlineLimit);
        return body;
    }

    [Fact]
    public void A_large_body_is_not_inlined_unless_asked_for()
    {
        var body = LargeBody();
        var shaped = PlcCodeOutput.Shape("PRG_Main", "PROGRAM PRG_Main", body, new CodeReadOptions(IncludeGraphicalXml: true));
        Assert.Null(shaped.Implementation);
        Assert.Null(shaped.ImplementationLength);
        Assert.NotNull(shaped.Notice);
        Assert.Contains("network=", shaped.Notice);
        Assert.Contains("toFile=true", shaped.Notice);
        Assert.Contains("inlineLargeBody=true", shaped.Notice);
        Assert.Equal(120, shaped.Body!.NetworkCount);
        Assert.NotNull(shaped.ImplementationView);

        var forced = PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions(IncludeGraphicalXml: true, InlineLargeBody: true));
        Assert.Equal(body, forced.Implementation);
        Assert.Null(forced.Notice);

        var one = PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions(Network: "7"));
        Assert.NotNull(one.Implementation);
        Assert.Null(one.Notice);
        Assert.Equal(7, one.Network);
        Assert.Equal(GraphicalBodyInfo.Of(body)!.BodyHash, one.Body!.BodyHash);

        // A small body is inlined as before, and a view-only read never carries a notice.
        var small = PlcCodeOutput.Shape("PRG_Main", null, NwlValidatorTests.Base(), new CodeReadOptions(IncludeGraphicalXml: true));
        Assert.NotNull(small.Implementation);
        Assert.Null(small.Notice);
        Assert.Null(PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions()).Notice);
    }

    [Fact]
    public void A_large_body_still_goes_to_a_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), "TwinCatMcpTests", Guid.NewGuid().ToString("N"));
        try
        {
            var body = LargeBody();
            var shaped = PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions(ToFile: true, OutputDirectory: directory));
            Assert.Null(shaped.Notice);
            Assert.Equal(body, File.ReadAllText(shaped.ImplementationFile!.Path));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class PlcImportExportCheckTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TwinCatMcpTests", Guid.NewGuid().ToString("N"));

    public PlcImportExportCheckTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, string text, Encoding? encoding = null)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(true));
        return path;
    }

    // ---- export ----

    [Theory]
    [InlineData("POUs^FB_Sample", "POUs.FB_Sample")]
    [InlineData("FB_Sample", "FB_Sample")]
    [InlineData("", "")]
    public void Tree_paths_become_dot_selections(string relative, string selection)
        => Assert.Equal(selection, PlcOpenSelection.FromRelativePath(relative));

    [Theory]
    [InlineData("POUs^FB.Sample")]
    [InlineData("POUs^FB_A;FB_B")]
    [InlineData("POUs^^FB_Sample")]
    public void Segments_with_selection_separators_are_refused(string relative)
        => Assert.Throws<ArgumentException>(() => PlcOpenSelection.FromRelativePath(relative));

    [Fact]
    public void An_export_does_not_overwrite_a_file_unless_asked()
    {
        var existing = Write("export.xml", "<project/>");
        var error = Assert.Throws<ArgumentException>(() => PlcExportTarget.Check(existing, [], overwrite: false));
        Assert.Contains("overwrite=true", error.Message);
        Assert.Equal((existing, true), PlcExportTarget.Check(existing, [], overwrite: true));
        Assert.Equal((Path.Combine(_directory, "new.xml"), false), PlcExportTarget.Check(Path.Combine(_directory, "new.xml"), [], overwrite: false));
    }

    [Theory]
    [InlineData("FB_Sample.TcPOU")]
    [InlineData("Plc.plcproj")]
    [InlineData("Solution.sln")]
    [InlineData("Project.tsproj")]
    public void An_export_never_writes_a_twincat_file(string name)
    {
        var error = Assert.Throws<ArgumentException>(() => PlcExportTarget.Check(Path.Combine(_directory, name), [], overwrite: true));
        Assert.Contains("TwinCAT file extension", error.Message);
    }

    [Fact]
    public void An_export_into_the_plc_project_folder_is_refused()
    {
        var plc = Path.Combine(_directory, "Plc");
        Directory.CreateDirectory(Path.Combine(plc, "POUs"));
        Assert.Throws<ArgumentException>(() => PlcExportTarget.Check(Path.Combine(plc, "POUs", "export.xml"), [plc], overwrite: false));
        Assert.Throws<ArgumentException>(() => PlcExportTarget.Check(Path.Combine(plc, "export.xml"), [plc + Path.DirectorySeparatorChar], overwrite: false));
        // A sibling folder whose name starts the same is outside.
        Assert.False(PlcExportTarget.Check(Path.Combine(_directory, "Plc2", "export.xml"), [plc], overwrite: false).Exists);
        Assert.Throws<ArgumentException>(() => PlcExportTarget.Check("export.xml", [], overwrite: false));
        Assert.Throws<ArgumentException>(() => PlcExportTarget.Check(plc, [], overwrite: true));
    }

    // ---- PLCopen import ----

    private const string PlcOpen = """
        <?xml version="1.0" encoding="utf-8"?>
        <project xmlns="http://www.plcopen.org/xml/tc6_0200">
          <types><dataTypes><dataType name="ST_Data"><baseType><struct/></baseType></dataType></dataTypes>
            <pous>
              <pou name="FB_Sample" pouType="functionBlock">
                <interface/>
                <actions><action name="ActReset"><body><FBD/></body></action></actions>
                <body><LD/></body>
                <addData>
                  <data name="http://www.3s-software.com/plcopenxml/method" handleUnknown="implementation"><Method name="Start" ObjectId="m1"><body><ST/></body></Method></data>
                  <data name="http://www.3s-software.com/plcopenxml/interfaceasplaintext" handleUnknown="implementation"><InterfaceAsPlainText/></data>
                  <data name="http://www.3s-software.com/plcopenxml/objectid" handleUnknown="discard"><ObjectId>o1</ObjectId></data>
                </addData>
              </pou>
            </pous>
          </types>
          <addData><data name="http://www.3s-software.com/plcopenxml/projectstructure" handleUnknown="discard">
            <ProjectStructure><Folder Name="POUs"><Folder Name="Drives"><Object Name="FB_Sample" ObjectId="o1"/></Folder></Folder></ProjectStructure>
          </data></addData>
        </project>
        """;

    [Fact]
    public void A_plcopen_manifest_lists_objects_folders_children_and_languages()
    {
        var manifest = PlcOpenManifest.Read(Write("export.xml", PlcOpen));
        var pou = manifest.Objects.Single(o => o.Name == "FB_Sample");
        Assert.Equal("functionBlock", pou.Kind);
        Assert.Equal("LD", pou.Language);
        Assert.Equal("POUs^Drives^FB_Sample", pou.LandingPath);
        Assert.Equal(new[] { "Action ActReset", "Method Start" }, pou.Children);
        Assert.True(pou.DeclarationAsPlainText);
        var type = manifest.Objects.Single(o => o.Name == "ST_Data");
        Assert.Null(type.Folder);
        Assert.Contains(manifest.Warnings, w => w.Contains("ST_Data") && w.Contains("project root"));
        Assert.Matches("^[0-9a-f]{64}$", manifest.Sha256);
    }

    [Fact]
    public void A_file_that_is_not_plcopen_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PlcOpenManifest.Read(Write("other.xml", "<project/>")));
        Assert.Throws<ArgumentException>(() => PlcOpenManifest.Read(Write("broken.xml", "<project xmlns=\"http://www.plcopen.org/xml/tc6_0200\">")));
        Assert.Throws<ArgumentException>(() => PlcOpenManifest.Read(Write("ansi.xml", PlcOpen.Replace("FB_Sample", "FB_Läpi"), Encoding.Latin1)));
        Assert.Throws<FileNotFoundException>(() => PlcOpenManifest.Read(Path.Combine(_directory, "missing.xml")));
    }

    // ---- native import ----

    private static string Pou(string name, string id, string body = "<ST><![CDATA[]]></ST>", string element = "POU", string members = "") =>
        $$"""<?xml version="1.0" encoding="utf-8"?><TcPlcObject Version="1.1.0.1"><{{element}} Name="{{name}}" Id="{{{id}}}" SpecialFunc="None"><Declaration><![CDATA[FUNCTION_BLOCK {{name}}]]></Declaration><Implementation>{{body}}</Implementation>{{members}}</{{element}}></TcPlcObject>""";

    private const string IdA = "11111111-2222-3333-4444-555555555555";
    private const string IdB = "66666666-7777-8888-9999-000000000000";
    private const string IdC = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    [Fact]
    public void A_valid_batch_passes()
    {
        var a = Write("FB_A.TcPOU", Pou("FB_A", IdA, members: $$"""<Method Name="M_Start" Id="{{{IdC}}}"><Declaration><![CDATA[]]></Declaration></Method>"""));
        var b = Write("FB_B.TcPOU", Pou("FB_B", IdB, NwlValidatorTests.Base()));
        var report = NativeImportCheck.Check([a, b], []);
        Assert.True(report.Passed, report.Error);
        Assert.Null(report.Error);
        Assert.Equal(new[] { "Method M_Start Id={" + IdC + "}" }, report.Files[0].Members);
    }

    [Fact]
    public void Each_defect_of_a_native_file_is_named()
    {
        string Problem(string fileName, string text, Encoding? encoding = null)
        {
            var report = NativeImportCheck.Check([Write(fileName, text, encoding)], []);
            Assert.False(report.Passed);
            return report.Error!;
        }

        Assert.Contains("not valid UTF-8", Problem("FB_Ansi.TcPOU", Pou("FB_Ansi", IdA).Replace("FUNCTION_BLOCK", "(* Käynnistys *) FUNCTION_BLOCK"), Encoding.Latin1));
        Assert.Contains("<GVL>", Problem("FB_Gvl.TcPOU", Pou("FB_Gvl", IdA, element: "GVL")));
        Assert.Contains("differs from the file name", Problem("FB_Other.TcPOU", Pou("FB_Sample", IdA)));
        Assert.Contains("no Id", Problem("FB_NoId.TcPOU", Pou("FB_NoId", IdA).Replace($" Id=\"{{{IdA}}}\"", "")));
        Assert.Contains("not a GUID", Problem("FB_BadId.TcPOU", Pou("FB_BadId", "x")));
        Assert.Contains("not well-formed", Problem("FB_Broken.TcPOU", Pou("FB_Broken", IdA)[..^20]));
        Assert.Contains("<TcPlcObject>", Problem("FB_Root.TcPOU", "<Other/>"));
        Assert.Contains("not a TwinCAT PLC object file", Problem("FB_Text.txt", Pou("FB_Text", IdA)));
        var broken = BodyEdit.Apply(NwlValidatorTests.Base(), r => r.Element("XmlArchive")!.Element("TypeList")!.Remove());
        Assert.Contains("breaks", Problem("FB_Nwl.TcPOU", Pou("FB_Nwl", IdA, broken)));
    }

    [Fact]
    public void A_broken_graphical_body_can_be_imported_on_request()
    {
        var broken = BodyEdit.Apply(NwlValidatorTests.Base(), r => r.Element("XmlArchive")!.Element("TypeList")!.Remove());
        var report = NativeImportCheck.Check([Write("FB_Nwl.TcPOU", Pou("FB_Nwl", IdA, broken))], [], allowGraphicalRuleViolations: true);
        Assert.True(report.Passed, report.Error);
        Assert.Contains(report.Files[0].Warnings, w => w.StartsWith("Accepted as requested", StringComparison.Ordinal));
    }

    [Fact]
    public void Names_and_ids_twice_in_a_batch_are_refused()
    {
        var first = Write("FB_A.TcPOU", Pou("FB_A", IdA));
        Directory.CreateDirectory(Path.Combine(_directory, "copy"));
        var sameName = Path.Combine(_directory, "copy", "FB_A.TcPOU");
        File.WriteAllText(sameName, Pou("FB_A", IdB));
        var report = NativeImportCheck.Check([first, sameName], []);
        Assert.False(report.Passed);
        Assert.Contains("used by 2 files", report.Error);

        var sameId = Write("FB_C.TcPOU", Pou("FB_C", IdA.ToUpperInvariant()));
        report = NativeImportCheck.Check([first, sameId], []);
        Assert.False(report.Passed);
        Assert.Contains(IdA, report.Error);

        var memberId = Write("FB_D.TcPOU", Pou("FB_D", IdC, members: $$"""<Action Name="A_Reset" Id="{{{IdA}}}"></Action>"""));
        report = NativeImportCheck.Check([first, memberId], []);
        Assert.False(report.Passed);
        Assert.Contains("Action A_Reset", report.Error);
    }

    [Fact]
    public void Objects_that_exist_already_are_refused_or_reported()
    {
        var file = Write("FB_A.TcPOU", Pou("FB_A", IdA));
        var inFolder = NativeImportCheck.Check([file], [new KnownPlcObject("fb_a", null, "'TIPC^Plc^Plc Project^POUs^FB_A'", SameFolder: true)]);
        Assert.False(inFolder.Passed);
        Assert.Contains("target folder", inFolder.Error);

        var sameId = NativeImportCheck.Check([file], [new KnownPlcObject("FB_Other", "{" + IdA + "}", "file POUs\\FB_Other.TcPOU", SameFolder: false)]);
        Assert.False(sameId.Passed);
        Assert.Contains("already used by 'FB_Other'", sameId.Error);

        var elsewhere = NativeImportCheck.Check([file], [new KnownPlcObject("FB_A", IdB, "file Other\\FB_A.TcPOU", SameFolder: false)]);
        Assert.True(elsewhere.Passed, elsewhere.Error);
        Assert.Contains(elsewhere.Files[0].Warnings, w => w.Contains("exists already"));
    }
}
