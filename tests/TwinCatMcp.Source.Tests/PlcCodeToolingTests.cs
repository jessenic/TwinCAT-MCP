using TwinCatMcp.Source;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

public sealed class GraphicalXmlTests
{
    private static string Body() => Nwl(
        Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB", 1))), "First"),
        Network(Assign("bQ2", Operand("bC")), "Second"));

    [Fact]
    public void Minify_round_trips_an_indented_body_to_the_same_model()
    {
        var pretty = Indent(Body());
        var minified = GraphicalXml.Minify(pretty);

        Assert.True(minified.Length < pretty.Length * 0.7);
        Assert.Equal(Body(), minified);
        Assert.True(GraphicalXml.SameModel(pretty, minified));
        Assert.Equal(GraphicalXml.Canonical(pretty), GraphicalXml.Canonical(minified));
        Assert.Equal(GraphicalCodeRenderer.Render(pretty), GraphicalCodeRenderer.Render(minified));
    }

    [Fact]
    public void Minify_keeps_leaf_values_including_empty_and_whitespace_ones()
    {
        var xml = "<NWL>\r\n  <a><v></v>\r\n<v>   </v><v>\"two  words\"</v></a>\r\n</NWL>";
        Assert.Equal("<NWL><a><v></v><v>   </v><v>\"two  words\"</v></a></NWL>", GraphicalXml.Minify(xml));
    }

    [Fact]
    public void A_changed_value_is_a_different_model_and_an_empty_leaf_differs_from_a_whitespace_leaf()
    {
        Assert.False(GraphicalXml.SameModel(Body(), Body().Replace("\"bC\"", "\"bD\"")));
        Assert.False(GraphicalXml.SameModel("<NWL><a><v></v></a></NWL>", "<NWL><a><v>\r\n  </v></a></NWL>"));
        Assert.False(GraphicalXml.SameModel(Body(), "<NWL><broken"));
    }

    [Fact]
    public void PrepareForWrite_breaks_lines_in_a_minified_body_only_and_keeps_the_model()
    {
        var minified = Body();
        var prepared = GraphicalXml.PrepareForWrite(minified);

        Assert.Contains("\r\n", prepared);
        Assert.True(GraphicalXml.SameModel(minified, prepared));
        Assert.Contains("<v></v>", prepared); // an empty leaf stays empty
        Assert.False(GraphicalXml.IsMinified(GraphicalXml.Parse(prepared)));

        var pretty = Indent(Body());
        Assert.Same(pretty, GraphicalXml.PrepareForWrite(pretty));
    }

    [Fact]
    public void Canonical_ignores_line_end_style_inside_values()
        => Assert.True(GraphicalXml.SameModel("<NWL><a><v>\"l1\r\nl2\"</v></a></NWL>", "<NWL><a><v>\"l1\nl2\"</v></a></NWL>"));
}

public sealed class NwlNetworksTests
{
    private static string Net(string target, string title = "", string label = "") => Network(Assign(target, Operand("bIn")), title, label);

    private static string Three() => Indent(Nwl(Net("bQ1", "Start"), Net("bQ2", "Run", "L_RUN"), Net("bQ3", "Stop")));

    [Fact]
    public void List_returns_number_title_label_and_size()
    {
        var list = NwlNetworks.List(Three());

        Assert.Equal([1, 2, 3], list.Select(n => n.Index));
        Assert.Equal(["Start", "Run", "Stop"], list.Select(n => n.Title));
        Assert.Equal("L_RUN", list[1].Label);
        Assert.All(list, n => Assert.True(n.Characters > 50));
    }

    [Fact]
    public void Get_selects_by_number_title_or_label()
    {
        var byNumber = NwlNetworks.Get(Three(), "2");
        Assert.Equal(byNumber, NwlNetworks.Get(Three(), "run"));
        Assert.Equal(byNumber, NwlNetworks.Get(Three(), "L_RUN"));
        Assert.Contains("\"bQ2\"", byNumber);
        Assert.DoesNotContain("\"bQ1\"", byNumber);
        Assert.Equal(Net("bQ2", "Run", "L_RUN"), NwlNetworks.Get(Three(), "2", minify: true));
        Assert.Equal(3, NwlNetworks.ResolveIndex(Three(), "Stop"));
    }

    [Fact]
    public void Selector_errors_name_the_problem()
    {
        Assert.Contains("3 network(s)", Assert.Throws<ArgumentException>(() => NwlNetworks.Get(Three(), "4")).Message);
        Assert.Contains("'Start'", Assert.Throws<ArgumentException>(() => NwlNetworks.Get(Three(), "Nope")).Message);
        var twice = Nwl(Net("bQ1", "Same"), Net("bQ2", "Same"));
        Assert.Contains("use the number", Assert.Throws<ArgumentException>(() => NwlNetworks.Get(twice, "Same")).Message);
        Assert.Throws<ArgumentException>(() => NwlNetworks.List("<SFC><x /></SFC>"));
    }

    [Fact]
    public void Replace_changes_only_the_selected_network()
    {
        var body = Three();
        var result = NwlNetworks.Replace(body, "Run", Net("bNew", "Run2"));

        Assert.Equal(["Start", "Run2", "Stop"], NwlNetworks.List(result).Select(n => n.Title));
        Assert.Equal(NwlNetworks.Get(body, "1"), NwlNetworks.Get(result, "1"));
        Assert.Equal(NwlNetworks.Get(body, "3"), NwlNetworks.Get(result, "3"));
        // Everything outside the network is kept text for text.
        var cut = body.IndexOf(NwlNetworks.Get(body, "2"), StringComparison.Ordinal);
        Assert.True(cut > 0);
        Assert.StartsWith(body[..cut], result);
    }

    [Theory]
    [InlineData(1, new[] { "New", "Start", "Run", "Stop" })]
    [InlineData(3, new[] { "Start", "Run", "New", "Stop" })]
    [InlineData(4, new[] { "Start", "Run", "Stop", "New" })]
    [InlineData(0, new[] { "Start", "Run", "Stop", "New" })]
    public void Insert_places_the_network_at_the_position(int position, string[] expected)
    {
        var result = NwlNetworks.Insert(Three(), position, Net("bNew", "New"));
        Assert.Equal(expected, NwlNetworks.List(result).Select(n => n.Title));
    }

    [Fact]
    public void Insert_into_an_empty_body_and_out_of_range()
    {
        Assert.Single(NwlNetworks.List(NwlNetworks.Insert(Nwl(), 0, Net("bNew", "New"))));
        Assert.Throws<ArgumentException>(() => NwlNetworks.Insert(Three(), 6, Net("bNew")));
    }

    [Fact]
    public void Delete_removes_the_network_and_insert_of_it_restores_the_model()
    {
        var body = Three();
        var removed = NwlNetworks.Get(body, "2");
        var without = NwlNetworks.Delete(body, "2");

        Assert.Equal(["Start", "Stop"], NwlNetworks.List(without).Select(n => n.Title));
        Assert.True(GraphicalXml.SameModel(body, NwlNetworks.Insert(without, 2, removed)));
    }

    [Fact]
    public void A_replacement_that_is_not_a_network_is_refused()
    {
        Assert.Throws<ArgumentException>(() => NwlNetworks.Replace(Three(), "1", "<o><v n=\"Title\">\"x\"</v></o>"));
        Assert.Throws<ArgumentException>(() => NwlNetworks.Replace(Three(), "1", "<o><broken"));
        Assert.Throws<ArgumentException>(() => NwlNetworks.Replace(Three(), "1", Three()));
    }

    [Fact]
    public void RenderNetwork_shows_one_network_with_its_real_number()
    {
        var view = NwlNetworks.RenderNetwork(Three(), "Stop")!;
        Assert.Contains("// ---- Network 3: Stop", view);
        Assert.Contains("bQ3 := bIn;", view);
        Assert.DoesNotContain("bQ1", view);
    }

    [Fact]
    public void Validate_accepts_null_flags_matching_flags_and_operator_boxes_with_only_EN_named()
    {
        var ok = Nwl(
            Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB")))),
            Network(Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [0, 1]))),
            Network(Assign("bQ3", Box("ADD", Operand("bEn") + Operand("n1") + Operand("n2"), inputNames: ["EN"], en: true))),
            Network(Assign("bQ4", Box("TON", Operand("bA") + Operand("tPt"), inputFlags: [1, 0], inputNames: ["IN", "PT"], instance: "fbLatch", callType: "FunctionBlock"))));

        Assert.Empty(NwlNetworks.Validate(ok));
        Assert.Empty(NwlNetworks.Validate("<SFC><x /></SFC>"));
        Assert.Empty(NwlNetworks.Validate("not xml"));
    }

    [Fact]
    public void Validate_reports_flags_and_names_that_do_not_line_up_with_the_inputs()
    {
        var bad = Nwl(
            Network(Assign("bQ1", Operand("bA")), "Fine"),
            Network(Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [0, 1, 0], id: "7L")), "Interlock"),
            Network(Assign("bQ3", Box("TON", Operand("bA"), inputNames: ["IN", "PT"], instance: "fbLatch", callType: "FunctionBlock"))));

        var issues = NwlNetworks.Validate(bad);

        Assert.Equal(2, issues.Count);
        Assert.Equal(2, issues[0].Network);
        Assert.Contains("network 2 'Interlock', box AND id 7L: 2 input(s) in InputItems but 3 entries in InputFlags", issues[0].Message);
        Assert.Equal(3, issues[1].Network);
        Assert.Contains("box TON (fbLatch)", issues[1].Message);
        Assert.Contains("1 input(s) in InputItems but 2 name(s)", issues[1].Message);
    }

    [Fact]
    public void NewIssues_separates_what_a_write_introduces_from_what_was_there_even_when_networks_shift()
    {
        var broken = Network(Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [1])), "Old");
        var previous = Nwl(broken);
        var alsoBroken = Network(Assign("bQ9", Box("OR", Operand("bA") + Operand("bB") + Operand("bC"), inputFlags: [0, 0], callType: "Or")), "New");

        var (introduced, existing) = NwlNetworks.NewIssues(previous, Nwl(Network(Assign("bQ1", Operand("bA"))), broken, alsoBroken));

        Assert.Single(existing);
        Assert.Equal(2, existing[0].Network);
        Assert.Single(introduced);
        Assert.Contains("box OR", introduced[0].Message);

        Assert.Equal(2, NwlNetworks.NewIssues(null, Nwl(broken, alsoBroken)).Introduced.Count);
        Assert.Empty(NwlNetworks.NewIssues(previous, previous).Introduced);
    }
}

public sealed class NwlNegationRenderingTests
{
    [Fact]
    public void Per_input_negation_from_InputFlags_is_rendered_on_the_right_input()
    {
        var inner = Box("OR", Operand("bC") + Operand("bD"), callType: "Or");
        var box = Box("AND", Operand("bA") + inner + Operand("bB"), inputFlags: [0, 1, 0]);

        var text = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", box))))!;

        Assert.Contains("bQ := (bA AND NOT ((bC OR bD)) AND bB);", text);
        Assert.DoesNotContain("WARNING", text);
    }

    [Fact]
    public void Negated_operand_negated_box_output_and_negated_coil()
    {
        var text = GraphicalCodeRenderer.Render(Nwl(
            Network(Assign("bQ1", Box("AND", Operand("bA", 1) + Operand("bB")))),
            Network(Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), boxFlags: 1))),
            Network(Assign("bQ3", Operand("bA"), flags: 1))))!;

        Assert.Contains("bQ1 := (NOT bA AND bB);", text);
        Assert.Contains("bQ2 := NOT ((bA AND bB));", text);
        Assert.Contains("bQ3 := NOT (bA);", text);
    }

    [Fact]
    public void Named_input_of_a_function_block_is_negated_by_its_flag()
    {
        var box = Box("TON", Operand("bA") + Operand("tPt"), inputFlags: [1, 0], inputNames: ["IN", "PT"], instance: "fbLatch", callType: "FunctionBlock");
        var text = GraphicalCodeRenderer.Render(Nwl(Network(box)))!;
        Assert.Contains("fbLatch(IN := NOT (bA), PT := tPt);", text);
    }

    [Fact]
    public void A_flag_list_that_does_not_match_the_inputs_is_called_out_in_the_view()
    {
        var box = Box("AND", Operand("bA") + Operand("bB"), inputFlags: [0, 0, 1]);
        var text = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", box))))!;
        Assert.Contains("WARNING: box AND has 2 input(s) but 3 InputFlags entries", text);
    }
}

public sealed class PlcCodeComparisonTests
{
    [Fact]
    public void Text_matches_across_line_end_style_and_trailing_line_breaks_only()
    {
        Assert.True(PlcCodeComparison.Check("a := 1;\r\nb := 2;\r\n", "a := 1;\nb := 2;").Matches);
        Assert.Equal(PlcCodeComparison.Fingerprint("a := 1;\r\n"), PlcCodeComparison.Fingerprint("a := 1;"));
        Assert.False(PlcCodeComparison.Check("a := 1;", "a := 1; ").Matches);
        Assert.False(PlcCodeComparison.Check("a := 1;", " a := 1;").Matches);
    }

    [Fact]
    public void States_tell_empty_unchanged_and_different_apart()
    {
        var empty = PlcCodeComparison.Check("a := 1;", "", "old;");
        Assert.Equal(("empty", false, 0), (empty.State, empty.Matches, empty.StoredLength));
        Assert.Equal("empty", PlcCodeComparison.Check("a := 1;", null).State);
        Assert.Equal("empty", PlcCodeComparison.Check("a := 1;", "  \r\n").State);

        var unchanged = PlcCodeComparison.Check("a := 1;", "old;\r\n", "old;");
        Assert.Equal("unchanged", unchanged.State);
        Assert.Contains("from before the write", unchanged.Detail);

        var different = PlcCodeComparison.Check("a := 1;\nb := 2;", "a := 1;\nb := 3;", "old;");
        Assert.Equal("different", different.State);
        Assert.Contains("line 2", different.Detail);

        Assert.Equal("match", PlcCodeComparison.Check("", "").State);
    }

    [Fact]
    public void Graphical_bodies_are_compared_as_models()
    {
        var body = Nwl(Network(Assign("bQ", Operand("bA")), "T"));
        Assert.True(PlcCodeComparison.Check(body, Indent(body)).Matches);
        Assert.Equal(PlcCodeComparison.Fingerprint(body), PlcCodeComparison.Fingerprint(Indent(body)));

        var other = PlcCodeComparison.Check(body, Indent(body.Replace("\"bA\"", "\"bB\"")));
        Assert.Equal("different", other.State);
        Assert.Contains("first difference", other.Detail);
        Assert.Equal("empty", PlcCodeComparison.Check(body, "").State);
    }
}

public sealed class PlcObjectFileTests
{
    private const string Pou = """
        <?xml version="1.0" encoding="utf-8"?>
        <TcPlcObject Version="1.1.0.1">
          <POU Name="PRG_Main" Id="{11111111-1111-1111-1111-111111111111}" SpecialFunc="None">
            <Declaration><![CDATA[PROGRAM PRG_Main
        VAR
        END_VAR]]></Declaration>
            <Implementation>
              <NWL>
                <XmlArchive><Data><o xml:space="preserve" t="NWLImplementationObject" /></Data></XmlArchive>
              </NWL>
            </Implementation>
            <Action Name="ActSafety" Id="{22222222-2222-2222-2222-222222222222}">
              <Implementation>
                <ST><![CDATA[bQ := bA;]]></ST>
              </Implementation>
            </Action>
            <Action Name="ActEmpty" Id="{33333333-3333-3333-3333-333333333333}">
              <Implementation>
                <ST><![CDATA[]]></ST>
              </Implementation>
            </Action>
            <Property Name="Value" Id="{44444444-4444-4444-4444-444444444444}">
              <Declaration><![CDATA[PROPERTY Value : INT]]></Declaration>
              <Get Name="Get" Id="{55555555-5555-5555-5555-555555555555}">
                <Declaration><![CDATA[VAR
        END_VAR]]></Declaration>
                <Implementation>
                  <ST><![CDATA[Value := 1;]]></ST>
                </Implementation>
              </Get>
            </Property>
          </POU>
        </TcPlcObject>
        """;

    [Fact]
    public void Finds_the_object_its_members_and_accessors_with_ids_and_bodies()
    {
        var pou = PlcObjectFile.FindInText(Pou, ["PRG_Main"])!;
        Assert.Equal("{11111111-1111-1111-1111-111111111111}", pou.Id);
        Assert.Equal("NWL", pou.ImplementationLanguage);
        Assert.StartsWith("<NWL>", pou.Implementation);
        Assert.StartsWith("PROGRAM PRG_Main", pou.Declaration);

        var action = PlcObjectFile.FindInText(Pou, ["PRG_Main", "actsafety"])!;
        Assert.Equal("{22222222-2222-2222-2222-222222222222}", action.Id);
        Assert.Equal(("ST", "bQ := bA;", null), (action.ImplementationLanguage, action.Implementation, action.Declaration));

        Assert.Equal("", PlcObjectFile.FindInText(Pou, ["PRG_Main", "ActEmpty"])!.Implementation);
        Assert.Equal("Value := 1;", PlcObjectFile.FindInText(Pou, ["PRG_Main", "Value", "Get"])!.Implementation);
        Assert.Null(PlcObjectFile.FindInText(Pou, ["PRG_Main", "Value"])!.Implementation);
    }

    [Fact]
    public void Missing_member_file_or_names_give_null()
    {
        Assert.Null(PlcObjectFile.FindInText(Pou, ["PRG_Main", "ActMissing"]));
        Assert.Null(PlcObjectFile.FindInText(Pou, []));
        Assert.Null(PlcObjectFile.Find(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".TcPOU"), ["PRG_Main"]));
    }

    [Fact]
    public void Reads_a_file_from_disk()
    {
        var path = Path.Combine(Path.GetTempPath(), "tcmcp-" + Guid.NewGuid().ToString("N") + ".TcPOU");
        File.WriteAllText(path, Pou);
        try { Assert.Equal("bQ := bA;", PlcObjectFile.Find(path, ["PRG_Main", "ActSafety"])!.Implementation); }
        finally { File.Delete(path); }
    }
}

public sealed class ToolFilePathsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tcmcp-files-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void TextOrFile_wants_exactly_one_source()
    {
        Assert.Equal("abc", ToolFilePaths.TextOrFile("abc", null, "text", "textFile"));
        Assert.Equal("", ToolFilePaths.TextOrFile("", " ", "text", "textFile"));
        Assert.Contains("not both", Assert.Throws<ArgumentException>(() => ToolFilePaths.TextOrFile("abc", @"C:\x.txt", "text", "textFile")).Message);
        Assert.Contains("textFile", Assert.Throws<ArgumentException>(() => ToolFilePaths.TextOrFile(null, null, "text", "textFile")).Message);
    }

    [Fact]
    public void WriteOutput_creates_a_new_file_each_time_and_ReadInput_reads_it_back()
    {
        var first = ToolFilePaths.WriteOutput(_dir, "PRG_Main^Act:1", ".xml", "<NWL>ä</NWL>");
        var second = ToolFilePaths.WriteOutput(_dir, "PRG_Main^Act:1", ".XML", "other");

        Assert.NotEqual(first.Path, second.Path);
        Assert.StartsWith(_dir, first.Path);
        Assert.StartsWith("PRG_Main_Act_1-", Path.GetFileName(first.Path));
        Assert.EndsWith(".xml", second.Path);
        Assert.Equal(new FileInfo(first.Path).Length, first.Bytes);
        Assert.Equal(PlcCodeComparison.Sha256("<NWL>ä</NWL>"), first.Sha256);
        Assert.Equal("<NWL>ä</NWL>", ToolFilePaths.ReadInput(first.Path, "file"));
        Assert.Equal("<NWL>ä</NWL>", ToolFilePaths.TextOrFile(null, first.Path, "text", "file"));
    }

    [Fact]
    public void Paths_must_be_absolute_exist_and_lie_outside_system_folders()
    {
        Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(@"relative\body.xml", "file"));
        Assert.Throws<FileNotFoundException>(() => ToolFilePaths.ReadInput(Path.Combine(_dir, "missing.xml"), "file"));
        Assert.Throws<ArgumentException>(() => ToolFilePaths.WriteOutput("relative", "a", ".xml", "x"));
        Assert.Throws<ArgumentException>(() => ToolFilePaths.WriteOutput(_dir, "a", ".tcpou", "x"));
        Assert.Throws<ArgumentException>(() => ToolFilePaths.WriteOutput(_dir, "a", ".exe", "x"));

        if (!OperatingSystem.IsWindows()) return;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(ToolFilePaths.IsInSystemFolder(Path.Combine(windows, "win.ini")));
        Assert.True(ToolFilePaths.IsInSystemFolder(@"C:\TwinCAT\3.1\Boot\Plc\Port_851.app".Replace("C:\\", Path.GetPathRoot(windows)!)));
        Assert.False(ToolFilePaths.IsInSystemFolder(_dir));
        Assert.Contains("system folder", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(Path.Combine(windows, "win.ini"), "file")).Message);
        Assert.Contains("system folder", Assert.Throws<ArgumentException>(() => ToolFilePaths.WriteOutput(Path.Combine(windows, "Temp", "x"), "a", ".xml", "x")).Message);
    }

    [Fact]
    public void An_output_directory_that_is_a_file_is_refused()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "existing.xml");
        File.WriteAllText(file, "keep");
        Assert.Throws<ArgumentException>(() => ToolFilePaths.WriteOutput(file, "a", ".xml", "x"));
        Assert.Equal("keep", File.ReadAllText(file));
    }
}

public sealed class PlcCodeOutputTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tcmcp-out-" + Guid.NewGuid().ToString("N"));
    private static readonly string Body = Indent(Nwl(Network(Assign("bQ1", Operand("bA")), "One"), Network(Assign("bQ2", Operand("bB")), "Two")));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Graphical_xml_is_returned_only_on_request_and_can_be_minified()
    {
        var plain = PlcCodeOutput.Shape("ActFbd1", null, Body, new CodeReadOptions());
        Assert.Null(plain.Implementation);
        Assert.Contains("bQ1 := bA;", plain.ImplementationView);
        Assert.Null(plain.Networks);

        var full = PlcCodeOutput.Shape("ActFbd1", null, Body, new CodeReadOptions(IncludeGraphicalXml: true, ListNetworks: true, IncludeView: false));
        Assert.Equal(Body, full.Implementation);
        Assert.Null(full.ImplementationView);
        Assert.Equal(2, full.Networks!.Count);

        var minified = PlcCodeOutput.Shape("ActFbd1", null, Body, new CodeReadOptions(IncludeGraphicalXml: true, Minify: true));
        Assert.Equal(GraphicalXml.Minify(Body), minified.Implementation);
        Assert.Equal(minified.Implementation!.Length, minified.ImplementationLength);
    }

    [Fact]
    public void One_network_can_be_selected()
    {
        var one = PlcCodeOutput.Shape("ActFbd1", null, Body, new CodeReadOptions(Network: "Two", Minify: true));
        Assert.Equal(2, one.Network);
        Assert.StartsWith("<o>", one.Implementation);
        Assert.Contains("// ---- Network 2: Two", one.ImplementationView);
        Assert.DoesNotContain("bQ1", one.ImplementationView);

        Assert.Contains("ST", Assert.Throws<ArgumentException>(() => PlcCodeOutput.Shape("ActSt", null, "a := 1;", new CodeReadOptions(Network: "1"))).Message);
    }

    [Fact]
    public void Structured_text_passes_through_and_to_file_returns_paths_instead_of_text()
    {
        var st = PlcCodeOutput.Shape("ActSafety", "VAR\nEND_VAR", "a := 1;", new CodeReadOptions(Minify: true));
        Assert.Equal(("VAR\nEND_VAR", "a := 1;", null), (st.Declaration, st.Implementation, st.ImplementationView));

        var filed = PlcCodeOutput.Shape("ActFbd1", "VAR\nEND_VAR", Body, new CodeReadOptions(ToFile: true, OutputDirectory: _dir));
        Assert.Null(filed.Implementation);
        Assert.Null(filed.Declaration);
        Assert.Equal(Body, File.ReadAllText(filed.ImplementationFile!.Path));
        Assert.EndsWith(".xml", filed.ImplementationFile.Path);
        Assert.Equal("VAR\nEND_VAR", File.ReadAllText(filed.DeclarationFile!.Path));
        Assert.Contains("bQ1 := bA;", filed.ImplementationView);

        var stFile = PlcCodeOutput.Shape("ActSafety", null, "a := 1;", new CodeReadOptions(ToFile: true, OutputDirectory: _dir));
        Assert.EndsWith(".st", stFile.ImplementationFile!.Path);
        Assert.Null(stFile.DeclarationFile);
    }
}
