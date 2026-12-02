using System.Text;
using System.Xml.Linq;
using TwinCatMcp.Source.Models;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>Serialization of graphical bodies: what may change (layout) and what may not (any value).</summary>
public sealed class GraphicalXmlSerializationTests
{
    private static string LeafValue(string xml, string n)
        => XElement.Parse(xml, LoadOptions.PreserveWhitespace).Descendants("v").First(e => (string?)e.Attribute("n") == n).Value;

    [Fact]
    public void An_empty_element_is_the_same_model_in_both_spellings()
    {
        Assert.True(GraphicalXml.SameModel("<NWL><a><v></v><l2 n=\"Names\"></l2></a></NWL>", "<NWL><a><v /><l2 n=\"Names\" /></a></NWL>"));
        Assert.True(PlcCodeComparison.Same("<NWL><a><v></v></a></NWL>", "<NWL>\r\n  <a>\r\n    <v/>\r\n  </a>\r\n</NWL>"));
        Assert.Equal(PlcCodeComparison.Fingerprint("<NWL><a><v></v></a></NWL>"), PlcCodeComparison.Fingerprint("<NWL><a><v /></a></NWL>"));
        // A whitespace value is still a different model.
        Assert.False(GraphicalXml.SameModel("<NWL><a><v></v></a></NWL>", "<NWL><a><v> </v></a></NWL>"));
    }

    [Fact]
    public void Minify_keeps_both_spellings_of_an_empty_element_as_written()
        => Assert.Equal("<NWL><a><v></v><n /></a></NWL>", GraphicalXml.Minify("<NWL>\r\n <a>\r\n  <v></v>\r\n  <n />\r\n </a>\r\n</NWL>"));

    [Fact]
    public void A_carriage_return_written_as_a_character_reference_stays_one()
    {
        var xml = "<NWL>\r\n  <a>\r\n    <v n=\"Comment\">\"l1&#xD;&#xA;l2\"</v>\r\n  </a>\r\n</NWL>";
        Assert.Equal("\"l1\r\nl2\"", LeafValue(xml, "Comment"));

        var minified = GraphicalXml.Minify(xml);
        Assert.Contains("\"l1&#xD;&#xA;l2\"", minified);
        Assert.Equal("\"l1\r\nl2\"", LeafValue(minified, "Comment"));
        Assert.Equal("\"l1\r\nl2\"", LeafValue(GraphicalXml.PrepareForWrite(minified), "Comment"));
    }

    [Fact]
    public void A_raw_line_break_in_a_value_stays_raw()
    {
        var xml = "<NWL>\r\n  <a>\r\n    <v n=\"Comment\">\"l1\r\nl2\"</v>\r\n  </a>\r\n</NWL>";
        var minified = GraphicalXml.Minify(xml);
        Assert.Contains("\"l1\r\nl2\"", minified);
        Assert.Equal(LeafValue(xml, "Comment"), LeafValue(minified, "Comment"));
    }

    [Fact]
    public void Attributes_tabs_cdata_and_escapes_survive()
    {
        var xml = "<NWL>\r\n <a x=\" a  b \" y=\"1&#x9;2&#xA;3\" xml:space=\"preserve\">\r\n  <v n=\"T\">\"a\tb\"</v>\r\n  <v n=\"C\"><![CDATA[  ]]></v>\r\n  <v n=\"E\">&lt;x&gt; &amp; \"q\"</v>\r\n </a>\r\n</NWL>";
        var before = XElement.Parse(xml, LoadOptions.PreserveWhitespace).Element("a")!;
        var minified = GraphicalXml.Minify(xml);
        var after = XElement.Parse(minified, LoadOptions.PreserveWhitespace).Element("a")!;

        Assert.Equal(before.Attribute("x")!.Value, after.Attribute("x")!.Value);
        Assert.Equal(before.Attribute("y")!.Value, after.Attribute("y")!.Value);
        Assert.Equal("preserve", after.Attribute(XNamespace.Xml + "space")!.Value);
        Assert.Equal("\"a\tb\"", LeafValue(minified, "T"));
        Assert.Equal("  ", LeafValue(minified, "C"));
        Assert.Contains("<![CDATA[  ]]>", minified);
        Assert.Equal("<x> & \"q\"", LeafValue(minified, "E"));
    }

    [Fact]
    public void PrepareForWrite_lays_out_every_part_that_has_no_layout()
    {
        // A minified network inside a body that has layout elsewhere: what reading one network with
        // minifyGraphicalXml and putting it back produces.
        var pretty = Indent(Nwl(Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"))), "One"), Network(Assign("bQ2", Operand("bC")), "Two")));
        var mixed = NwlNetworks.Replace(pretty, "1", NwlNetworks.Get(pretty, "1", minify: true));
        Assert.DoesNotContain("\n", NwlNetworks.Get(mixed, "1"));

        var prepared = GraphicalXml.PrepareForWrite(mixed);
        Assert.Contains("\r\n", NwlNetworks.Get(prepared, "1"));
        Assert.Equal(NwlNetworks.Get(pretty, "2"), NwlNetworks.Get(prepared, "2"));   // the laid-out part is untouched
        Assert.Contains("<v></v>", NwlNetworks.Get(prepared, "1"));                   // empty leaves stay empty
        Assert.True(GraphicalXml.SameModel(pretty, prepared));

        // An element with one line break of its own is left as it is; its unformatted children are not.
        var oneBreak = Nwl(Network(Assign("bQ1", Operand("bA")), "One").Replace("<l2 n=\"NetworkItems\">", "\r\n<l2 n=\"NetworkItems\">"));
        var preparedOneBreak = GraphicalXml.PrepareForWrite(oneBreak);
        Assert.True(GraphicalXml.SameModel(oneBreak, preparedOneBreak));
        Assert.Contains("<l2 n=\"NetworkItems\">\r\n", preparedOneBreak);

        // Nothing to do: the text is returned as given.
        Assert.Same(pretty, GraphicalXml.PrepareForWrite(pretty));
    }
}

public sealed class NwlNetworkEditRulesTests
{
    private static string TwoNetworks(string comment) => Indent(Nwl(
            Network(Assign("bQ1", Operand("bA")), "One"),
            Network(Assign("bQ2", Operand("bB")), "Two")))
        .Replace("<v n=\"Comment\">\"\"</v>", $"<v n=\"Comment\">\"{comment}\"</v>");

    [Theory]
    [InlineData("l1&#xD;&#xA;l2")]
    [InlineData("l1\r\nl2")]
    [InlineData("plain")]
    public void Replacing_a_network_with_itself_changes_no_character_of_the_body(string comment)
    {
        var body = TwoNetworks(comment);
        Assert.Equal(body, NwlNetworks.Replace(body, "2", NwlNetworks.Get(body, "2")));
    }

    [Fact]
    public void Delete_and_insert_restore_the_body_exactly()
    {
        var body = Indent(Nwl(Network(Assign("bQ1", Operand("bA")), "One"), Network(Assign("bQ2", Operand("bB")), "Two"), Network(Assign("bQ3", Operand("bC")), "Three")));
        var deleted = NwlNetworks.Delete(body, "1");
        Assert.Equal(body, NwlNetworks.Insert(deleted, 1, NwlNetworks.Get(body, "1")));
    }

    [Fact]
    public void A_title_that_is_a_number_can_be_selected()
    {
        var body = Nwl(Network(Assign("bQ1", Operand("bA")), "20"), Network(Assign("bQ2", Operand("bB")), "10"));
        Assert.Equal(1, NwlNetworks.ResolveIndex(body, "20"));
        Assert.Equal(2, NwlNetworks.ResolveIndex(body, "10"));
        Assert.Equal(2, NwlNetworks.ResolveIndex(body, "#2"));
        Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => NwlNetworks.ResolveIndex(body, "30")).Message);
        Assert.Contains("does not exist", Assert.Throws<ArgumentException>(() => NwlNetworks.ResolveIndex(body, "#20")).Message);
    }

    [Fact]
    public void A_number_that_is_also_the_title_of_another_network_is_refused_as_ambiguous()
    {
        var body = Nwl(Network(Assign("bQ1", Operand("bA")), "2"), Network(Assign("bQ2", Operand("bB")), "1"));
        var error = Assert.Throws<ArgumentException>(() => NwlNetworks.ResolveIndex(body, "2")).Message;
        Assert.Contains("#2", error);
        Assert.Equal(2, NwlNetworks.ResolveIndex(body, "#2"));
        Assert.Equal(1, NwlNetworks.ResolveIndex(body, "#1"));

        // A title that equals its own position is not ambiguous.
        var same = Nwl(Network(Assign("bQ1", Operand("bA")), "1"), Network(Assign("bQ2", Operand("bB")), "2"));
        Assert.Equal(2, NwlNetworks.ResolveIndex(same, "2"));
    }

    [Fact]
    public void The_view_of_one_network_carries_its_number_without_touching_titles()
    {
        var body = Nwl(Network(Assign("bQ1", Operand("bA")), "A"), Network(Assign("bQ2", Operand("bB")), "see // ---- Network 1"));
        var view = NwlNetworks.RenderNetwork(body, "2")!;
        Assert.Contains("// ---- Network 2: see // ---- Network 1", view);
        Assert.Contains("bQ2 := bB;", view);
        Assert.DoesNotContain("bQ1", view);
    }

    [Fact]
    public void A_single_network_read_minified_goes_back_as_the_same_model()
    {
        var body = Indent(Nwl(Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"))), "One")));
        var shaped = PlcCodeOutput.Shape("PRG_Main", "PROGRAM PRG_Main", body, new CodeReadOptions(Network: "1", Minify: true));
        Assert.DoesNotContain("\n", shaped.Implementation);
        Assert.Contains("<v></v>", shaped.Implementation);
        Assert.True(GraphicalXml.SameModel(body, NwlNetworks.Replace(body, "1", shaped.Implementation!)));
    }

    [Fact]
    public void Ids_that_become_duplicates_are_reported()
    {
        var network = Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"), id: "7L")), "One");
        var body = Nwl(network);
        var copied = NwlNetworks.Insert(body, 0, network);

        var message = Assert.Single(NwlNetworks.NewDuplicateIds(body, copied));
        Assert.Contains("Id 7L", message);
        Assert.Contains("network 1, 2", message);

        // Duplicates the stored body already had are not reported again, nor is an insert with a new Id.
        Assert.Empty(NwlNetworks.NewDuplicateIds(copied, copied));
        Assert.Empty(NwlNetworks.NewDuplicateIds(body, NwlNetworks.Insert(body, 0, network.Replace("7L", "8L"))));
    }
}

public sealed class NwlInputCheckRulesTests
{
    private static string Fb(string inputs, string[]? names, int[]? flags = null, bool en = false)
        => Box("TON", inputs, inputFlags: flags, inputNames: names, instance: "fbLatch", callType: "FunctionBlock", en: en);

    [Fact]
    public void An_existing_mismatch_stays_existing_when_only_the_network_title_changes()
    {
        var broken = Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [1]));
        var (introduced, existing) = NwlNetworks.NewIssues(Nwl(Network(broken, "Old title")), Nwl(Network(broken, "New title")));
        Assert.Empty(introduced);
        Assert.Contains("New title", Assert.Single(existing).Message);
    }

    [Fact]
    public void A_new_mismatch_is_not_hidden_by_a_repaired_one_on_a_box_with_the_same_type_and_id()
    {
        var before = Nwl(
            Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [1]))),
            Network(Assign("bQ2", Box("AND", Operand("bX") + Operand("bY") + Operand("bZ"), inputFlags: [0, 1, 0]))));
        var after = Nwl(
            Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [1, 0]))),
            Network(Assign("bQ2", Box("AND", Operand("bY") + Operand("bZ"), inputFlags: [1]))));
        var (introduced, existing) = NwlNetworks.NewIssues(before, after);
        Assert.Contains("network 2", Assert.Single(introduced).Message);
        Assert.Empty(existing);
    }

    [Fact]
    public void Editing_a_box_that_already_mismatches_counts_as_introduced()
    {
        var before = Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b") + Operand("c"), inputFlags: [0, 1, 0, 0]))));
        var after = Nwl(Network(Assign("bQ", Box("AND", Operand("b") + Operand("c"), inputFlags: [0, 1, 0, 0]))));
        Assert.Single(NwlNetworks.NewIssues(before, after).Introduced);
    }

    [Fact]
    public void An_existing_mismatch_stays_existing_when_networks_are_inserted_in_front()
    {
        var broken = Network(Assign("bQ2", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [1])));
        var before = Nwl(broken);
        var after = NwlNetworks.Insert(before, 1, Network(Assign("bQ1", Operand("bC")), "New"));
        var (introduced, existing) = NwlNetworks.NewIssues(before, after);
        Assert.Empty(introduced);
        Assert.Equal(2, Assert.Single(existing).Network);
    }

    [Fact]
    public void A_function_block_call_needs_one_name_per_input()
    {
        Assert.Empty(NwlNetworks.Validate(Nwl(Network(Fb(Operand("bA") + Operand("tPt"), ["IN", "PT"])))));
        Assert.Empty(NwlNetworks.Validate(Nwl(Network(Fb(Operand("bEn") + Operand("bA") + Operand("tPt"), ["EN", "IN", "PT"], en: true)))));

        // An input removed with its flag, but not its name.
        Assert.Single(NwlNetworks.Validate(Nwl(Network(Fb(Operand("tPt"), ["IN", "PT"], flags: [0])))));
        // With EN: one real input removed.
        Assert.Single(NwlNetworks.Validate(Nwl(Network(Fb(Operand("bEn") + Operand("tPt"), ["EN", "IN", "PT"], en: true)))));
        // Names shrunk to just EN: the operator-box exemption does not apply to a function block.
        Assert.Single(NwlNetworks.Validate(Nwl(Network(Fb(Operand("bEn") + Operand("bA") + Operand("tPt"), ["EN"], en: true)))));
        // Names emptied: the inputs would become positional.
        Assert.Contains("0 name(s)", Assert.Single(NwlNetworks.Validate(Nwl(Network(Fb(Operand("bA") + Operand("tPt"), []))))).Message);
    }

    [Fact]
    public void Operator_boxes_keep_their_exemptions()
    {
        Assert.Empty(NwlNetworks.Validate(Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b")))))));
        Assert.Empty(NwlNetworks.Validate(Nwl(Network(Assign("bQ", Box("AND", Operand("bEn") + Operand("a") + Operand("b"), inputNames: ["EN"], en: true))))));
        // A function without stored names is accepted; one with a name list that does not match is not.
        Assert.Empty(NwlNetworks.Validate(Nwl(Network(Assign("x", Box("SEL", Operand("g") + Operand("a") + Operand("b"), callType: "Function"))))));
        Assert.Single(NwlNetworks.Validate(Nwl(Network(Assign("x", Box("SEL", Operand("g") + Operand("a") + Operand("b"), inputNames: ["G", "IN0"], callType: "Function"))))));
    }

    [Fact]
    public void An_empty_flag_list_is_reported_by_the_check_and_by_the_view_alike()
    {
        var emptyList = Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b"), inputFlags: []))));
        Assert.Single(NwlNetworks.Validate(emptyList));
        Assert.Contains("WARNING", GraphicalCodeRenderer.Render(emptyList));

        // A null InputFlags, or none at all, is "no negations".
        var none = Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b")))));
        Assert.Empty(NwlNetworks.Validate(none));
        Assert.DoesNotContain("WARNING", GraphicalCodeRenderer.Render(none));
        Assert.Empty(NwlNetworks.Validate(none.Replace("<n n=\"InputFlags\" />", "")));
    }
}

public sealed class NwlCoilRenderingTests
{
    [Theory]
    [InlineData(0, "bM := bA;")]
    [InlineData(1, "bM := NOT (bA);")]
    [InlineData(2, "bM S= bA;")]
    [InlineData(3, "bM R= bA;")]
    public void A_coil_in_the_middle_of_a_network_shows_set_and_reset_like_the_last_one(int flags, string expected)
    {
        var text = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Assign("bM", Operand("bA"), flags: flags)))))!;
        Assert.Contains(expected, text);
        Assert.Contains("bQ := bA;", text);
    }

    [Theory]
    [InlineData(0, "bS := (bA AND bB);")]
    [InlineData(1, "bS := NOT ((bA AND bB));")]
    [InlineData(2, "bS S= (bA AND bB);")]
    [InlineData(3, "bS R= (bA AND bB);")]
    public void A_box_output_stored_in_a_variable_shows_set_and_reset(int flags, string expected)
    {
        var box = Box("AND", Operand("bA") + Operand("bB"))
            .Replace("<l2 n=\"OutputItems\"><n /></l2>",
                $"<l2 n=\"OutputItems\" cet=\"Operand\"><o><v n=\"Operand\">\"bS\"</v><o n=\"Flags\" t=\"Flags\"><v n=\"Flags\">{flags}</v></o></o></l2>");
        Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(box)))!);
    }
}

/// <summary>The rules for file paths given to the code tools: what is read, from where, in which encoding.</summary>
public sealed class ToolFilePathSafetyTests : IDisposable
{
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TwinCatMcp-tests", $"paths-{Guid.NewGuid():N}");

    public ToolFilePathSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void An_ansi_file_is_refused_instead_of_being_read_with_replacement_characters()
    {
        if (!OperatingSystem.IsWindows()) return;
        // "sText := 'Käynnissä'; // °C" saved as Windows-1252 / Latin-1.
        var path = Write("body.st", Encoding.Latin1.GetBytes("sText := 'K\u00E4ynniss\u00E4'; // \u00B0C\r\nbQ := bA;"));
        var error = Assert.Throws<ArgumentException>(() => ToolFilePaths.TextOrFile(null, path, "newImplementationText", "newImplementationTextFile")).Message;
        Assert.Contains("not valid UTF-8", error);
        Assert.Contains("newImplementationTextFile", error);
    }

    [Fact]
    public void Utf8_and_utf16_with_a_byte_order_mark_are_read_and_damaged_text_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string text = "sText := 'K\u00E4ynniss\u00E4'; // \u00B0C";
        Assert.Equal(text, ToolFilePaths.ReadInput(Write("utf8.st", new UTF8Encoding(false).GetBytes(text)), "file"));
        Assert.Equal(text, ToolFilePaths.ReadInput(Write("utf8bom.st", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)]), "file"));
        Assert.Equal(text, ToolFilePaths.ReadInput(Write("utf16.txt", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)]), "file"));

        Assert.Contains("NUL", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(Write("utf16nobom.txt", Encoding.Unicode.GetBytes("bQ := bA;")), "file")).Message);
        Assert.Contains("U+FFFD", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(Write("damaged.st", Encoding.UTF8.GetBytes("// l\uFFFDmp\uFFFD")), "file")).Message);
    }

    [Theory]
    [InlineData("id_rsa")]
    [InlineData(".env")]
    [InlineData("settings.json")]
    [InlineData("MAIN.TcPOU")]
    public void Only_xml_st_and_txt_files_are_read(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Write(name, Encoding.UTF8.GetBytes("secret"));
        Assert.Contains(".xml, .st, .txt", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(path, "file")).Message);
    }

    [Fact]
    public void Network_and_device_paths_are_refused_for_input_and_output()
    {
        if (!OperatingSystem.IsWindows()) return;
        var local = Write("body.xml", Encoding.UTF8.GetBytes("<NWL />"));
        var share = @"\\localhost\" + local[0] + "$" + local[2..];
        foreach (var path in new[] { @"\\?\" + local, @"\\.\" + local, share, @"\\server.example\share\body.xml" })
        {
            Assert.Contains("network or device path", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(path, "file")).Message);
            Assert.Contains("network or device path", Assert.Throws<ArgumentException>(
                () => ToolFilePaths.WriteOutput(Path.GetDirectoryName(path), "MAIN-implementation", ".xml", "<NWL />")).Message);
        }

        // The same spellings of a system folder count as inside it.
        var ini = Path.Combine(Windows, "win.ini");
        Assert.True(ToolFilePaths.IsInSystemFolder(@"\\?\" + ini));
        Assert.True(ToolFilePaths.IsInSystemFolder(@"\\localhost\" + Windows[0] + "$" + ini[2..]));
        Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(@"\\?\" + ini, "file"));
    }

    [Fact]
    public void A_junction_into_a_system_folder_does_not_lead_around_the_rule()
    {
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_dir, "link");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Windows}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            mklink.WaitForExit(10000);
            if (mklink.ExitCode != 0 || !Directory.Exists(link))
                return; // junctions cannot be created here
        }
        try
        {
            Assert.Equal(Path.Combine(Windows, "Temp", "x.xml"), ToolFilePaths.ResolveLinks(Path.Combine(link, "Temp", "x.xml")), ignoreCase: true);
            Assert.Contains("system folder", Assert.Throws<ArgumentException>(() => ToolFilePaths.ReadInput(Path.Combine(link, "win.txt"), "file")).Message);
            Assert.Contains("system folder", Assert.Throws<ArgumentException>(
                () => ToolFilePaths.WriteOutput(Path.Combine(link, "Temp", "TwinCatMcp-never"), "MAIN", ".xml", "<NWL />")).Message);
            Assert.False(Directory.Exists(Path.Combine(Windows, "Temp", "TwinCatMcp-never")));
        }
        finally { Directory.Delete(link); }
    }
}

public sealed class FileWriteVerificationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TwinCatMcp-tests", $"verify-{Guid.NewGuid():N}");

    public FileWriteVerificationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void A_saved_region_is_compared_with_what_was_written()
    {
        var path = Path.Combine(_dir, "MAIN.TcPOU");
        File.WriteAllText(path, """
            <?xml version="1.0" encoding="utf-8"?>
            <TcPlcObject Version="1.1.0.1">
              <POU Name="MAIN" Id="{11111111-1111-1111-1111-111111111111}" SpecialFunc="None">
                <Declaration><![CDATA[PROGRAM MAIN]]></Declaration>
                <Implementation><ST><![CDATA[bQ := bA;]]></ST></Implementation>
              </POU>
            </TcPlcObject>
            """);

        Assert.True(SourceTools.VerifySaved(path, DeclarationEditor.Region.Implementation, "bQ := bA;\r\n").Matches);
        Assert.True(SourceTools.VerifySaved(path, DeclarationEditor.Region.Declaration, "PROGRAM MAIN").Matches);

        var stale = SourceTools.VerifySaved(path, DeclarationEditor.Region.Implementation, "bQ := bB;");
        Assert.False(stale.Matches);
        Assert.Equal("different", stale.State);

        File.Delete(path);
        Assert.Equal("unknown", SourceTools.VerifySaved(path, DeclarationEditor.Region.Implementation, "bQ := bB;").State);
    }
}
