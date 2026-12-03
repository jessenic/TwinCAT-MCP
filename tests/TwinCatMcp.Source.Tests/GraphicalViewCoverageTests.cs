using System.Text.RegularExpressions;
using System.Xml.Linq;
using TwinCatMcp.Source;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The synthetic A/B pairs from the renderer audit (Fixtures/RenderAudit, neutral names): each pair stores
/// different logic, so the views must differ, in the text or in the NOT RENDERED footer.
/// </summary>
public sealed class GraphicalRenderAuditTests
{
    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RenderAudit", name));

    private static string View(string name) => GraphicalCodeRenderer.Render(Fixture(name))!;

    [Theory]
    [InlineData("01", "coil fed through a negated assignment node")]
    [InlineData("02", "rising vs falling edge on an assignment node")]
    [InlineData("03", "edge on a box input (InputFlags)")]
    [InlineData("04", "rising vs falling edge operand")]
    [InlineData("05", "negated box output feeding another box")]
    [InlineData("06", "negated function block output")]
    [InlineData("07", "set on a box output operand")]
    [InlineData("09", "set coil in the middle of a network")]
    [InlineData("11", "operand text of a return coil")]
    [InlineData("12", "parallel branch mode")]
    [InlineData("14", "open operator pin")]
    [InlineData("15", "assignment without a value vs empty network")]
    [InlineData("22", "CFC set output")]
    [InlineData("23", "CFC negated box output")]
    [InlineData("24", "CFC negated function block output")]
    [InlineData("25", "CFC execution order")]
    [InlineData("26", "CFC function without a connected output")]
    [InlineData("31", "SFC branch container shape")]
    [InlineData("32", "SFC alternative vs parallel branch")]
    public void Each_pair_with_different_logic_renders_differently(string pair, string what)
    {
        Assert.False(View($"{pair}-A.xml") == View($"{pair}-B.xml"), $"Pair {pair} ({what}) renders the same view.");
    }

    [Fact]
    public void Single_cases_show_what_is_stored()
    {
        Assert.Contains("bDone R= tonA.Q;", View("08.xml"));
        Assert.Contains("bMid R= bA;", View("10.xml"));
        Assert.Contains("bOut := (NOT (bA OR bB) AND bC);", View("13.xml"));

        var method = View("16.xml");
        Assert.Matches(@"_r\w+ := fbAxis\.Start\(rTarget := rPos, nErr => nErrId\);", method);
        Assert.Matches(@"bOk := _r\w+;", method);
        Assert.Matches(@"bGo := \(_r\w+ AND bEnable\);", method);

        var function = View("17.xml");
        Assert.Contains("F_Scale(nIn := nRaw, bErr => bScaleErr)", function);
        Assert.DoesNotContain("bScaleErr := F_Scale", function);

        var commented = View("18.xml").Replace("\r\n", "\n").TrimEnd().Split('\n');
        Assert.Contains("commented out", commented[0]);
        Assert.All(commented.Skip(1), l => Assert.StartsWith("//", l));

        var il = View("19.xml");
        Assert.Contains("LD bStart", il);
        Assert.Contains("ST bRun", il);

        var rung = View("20.xml");
        Assert.Contains("_rung6 := (bStart AND NOT bRun);", rung);
        Assert.Contains("bRun := _rung6;", rung);
        Assert.Contains("bLamp := _rung6;", rung);

        // Coil flag 8 is a return (measured on XAE); a return does not use its operand, so other text is shown.
        var jump = View("21.xml");
        Assert.Contains("IF bSkip THEN RETURN; END_IF; (* coil operand Lbl_End, not used by a return *)", jump);
        Assert.Contains("(* unrendered BoxTreeReturn *)", jump);

        var latch = View("27.xml");
        Assert.Contains("feedback, previous cycle", latch);
        Assert.True(latch.Length < 400, latch);

        var kinds = View("28.xml");
        Assert.Contains("JMP Lbl_End", kinds);
        Assert.Contains("Lbl_End:", kinds);

        Assert.Contains("bOut := NOT (bA OR bB);", View("29.xml"));
        Assert.Contains("IF bEnable THEN _b5 := nIn; END_IF;", View("30.xml"));
    }

    [Fact]
    public void Cfc_statements_follow_the_stored_order_with_order_numbers()
    {
        var before = View("25-A.xml").Replace("\r\n", "\n").Split('\n');
        Assert.StartsWith("bOut := tonA.Q;  // #1", before[0]);
        Assert.StartsWith("tonA(IN := bA);", before[1]);
        Assert.Contains("// #2", before[1]);
    }
}

/// <summary>Every flag value in every position where a value is stored or read.</summary>
public sealed class NwlFlagPositionTests
{
    private static string Coil(string target, int flags) =>
        $"""<o><v n="Operand">"{target}"</v><o n="Flags" t="Flags"><v n="Flags">{flags}</v></o></o>""";

    private static string BoxWithStoredOutput(int flags) =>
        Box("AND", Operand("bA") + Operand("bB")).Replace("<l2 n=\"OutputItems\"><n /></l2>", $"<l2 n=\"OutputItems\" cet=\"Operand\">{Coil("bS", flags)}</l2>");

    [Theory]
    [InlineData(0, ":= ", "")]
    [InlineData(1, ":= NOT (", "")]
    [InlineData(2, "S= ", "")]
    [InlineData(3, "R= ", "")]
    [InlineData(16, ":= R_EDGE(", "")]
    [InlineData(32, ":= F_EDGE(", "")]
    [InlineData(64, ":= ", "(* FLAGS 64 ignored by TwinCAT here *)")]
    [InlineData(128, ":= ", "(* UNKNOWN FLAGS 128 *)")]
    [InlineData(130, "S= ", "(* UNKNOWN FLAGS 128 *)")]
    public void Coil_flags_read_the_same_in_all_three_positions(int flags, string op, string marker)
    {
        var last = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bS", Operand("bA"), flags: flags))))!;
        var middle = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Assign("bS", Operand("bA"), flags: flags)))))!;
        var boxOutput = GraphicalCodeRenderer.Render(Nwl(Network(BoxWithStoredOutput(flags))))!;

        foreach (var view in new[] { last, middle, boxOutput })
        {
            Assert.Contains("bS " + op, view);
            Assert.Contains(marker, view);
            Assert.DoesNotContain("NOT RENDERED", view);
        }
        Assert.Contains("bQ := bA;", middle);
    }

    [Theory]
    [InlineData(1, "NOT bA")]
    [InlineData(16, "R_EDGE(bA) AND")]
    [InlineData(32, "F_EDGE(bA) AND")]
    [InlineData(17, "NOT R_EDGE(bA)")]
    [InlineData(2, "bA (* S *)")]
    [InlineData(3, "bA (* R *)")]
    [InlineData(4, "bA (* FLAGS 4 ignored by TwinCAT here *)")]
    [InlineData(8, "bA (* FLAGS 8 ignored by TwinCAT here *)")]
    [InlineData(256, "bA (* UNKNOWN FLAGS 256 *)")]
    public void Operand_flags(int flags, string expected)
        => Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Box("AND", Operand("bA", flags) + Operand("bB"))))))!);

    [Theory]
    [InlineData(1, "NOT (bA)")]
    [InlineData(16, "R_EDGE(bA)")]
    [InlineData(32, "F_EDGE(bA)")]
    [InlineData(2, "bA (* S *)")]
    [InlineData(3, "bA (* R *)")]
    public void Input_flag_entries(int flags, string expected)
        => Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [flags, 0])))))!);

    [Fact]
    public void Box_node_negation_combines_with_the_input_flag_of_the_box_it_feeds()
    {
        var inner = Box("OR", Operand("bC") + Operand("bD"), callType: "Or", boxFlags: 1);
        var text = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Box("AND", Operand("bA") + inner, inputFlags: [0, 1])))))!;
        Assert.Contains("bQ := (bA AND NOT (NOT ((bC OR bD))));", text);
    }

    /// <summary>Measured on 3.1.4024.78 and 3.1.4026.27: 16 is R_EDGE, 32 is F_EDGE (docs/GRAPHICAL_PROBES.md, section 1).</summary>
    [Fact]
    public void Edge_bits_are_the_measured_ones_and_carry_no_marker()
    {
        Assert.Equal(16, NwlFlags.RisingEdgeBit);
        Assert.Equal(32, NwlFlags.FallingEdgeBit);
        var view = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Operand("bA", 16)))))!;
        Assert.Contains("bQ := R_EDGE(bA);", view);
        Assert.DoesNotContain("unverified", view);
    }

    [Theory]
    [InlineData(1, "bQ := NOT (bA);")]
    [InlineData(2, "bQ S= bA;")]
    [InlineData(3, "bQ R= bA;")]
    [InlineData(4, "IF bA THEN JMP bQ; END_IF;")]
    [InlineData(5, "IF NOT (bA) THEN JMP bQ; END_IF;")]
    [InlineData(20, "IF R_EDGE(bA) THEN JMP bQ; END_IF;")]
    [InlineData(8, "IF bA THEN RETURN; END_IF;")]
    [InlineData(9, "IF NOT (bA) THEN RETURN; END_IF;")]
    [InlineData(7, "IF bA THEN JMP bQ; END_IF; (* UNKNOWN FLAGS 3 *)")]
    [InlineData(12, "bQ := bA; (* UNKNOWN FLAGS 12 *)")]
    public void Coil_flags_include_jump_and_return(int flags, string expected)
        => Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Operand("bA"), flags: flags))))!);

    [Fact]
    public void A_jump_on_TRUE_is_unconditional()
    {
        var view = GraphicalCodeRenderer.Render(Nwl(Network(Assign("lblEnd", Operand("TRUE"), flags: 4))))!;
        Assert.Contains("JMP lblEnd;", view);
        Assert.DoesNotContain("IF ", view);
    }

    [Theory]
    [InlineData(4, "bS := (bA AND bB); (* FLAGS 4 ignored by TwinCAT here *)")]
    [InlineData(8, "bS := (bA AND bB); (* FLAGS 8 ignored by TwinCAT here *)")]
    public void Jump_and_return_bits_on_a_box_output_are_ignored(int flags, string expected)
        => Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(BoxWithStoredOutput(flags))))!);
}

/// <summary>Operator boxes keep the position of an open input; function block calls leave open named inputs out.</summary>
public sealed class NwlOpenPinTests
{
    private static string Open() => Operand("");

    [Theory]
    [InlineData("SEL", "Sel", "nOut := SEL(bG, <open>, nB);")]
    [InlineData("MUX", "Mux", "nOut := MUX(bG, <open>, nB);")]
    [InlineData("LIMIT", "Limit", "nOut := LIMIT(bG, <open>, nB);")]
    public void Function_like_operators(string type, string callType, string expected)
    {
        var box = Box(type, Operand("bG") + Open() + Operand("nB"), callType: callType);
        Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(Assign("nOut", box))))!);
    }

    [Theory]
    [InlineData("SUB", "Sub", "nOut := (<open> - nB);")]
    [InlineData("DIV", "Div", "nOut := (<open> / nB);")]
    [InlineData("GT", "Gt", "nOut := (<open> > nB);")]
    [InlineData(">=", "GreaterEqual", "nOut := (<open> >= nB);")]
    [InlineData("LT", "Lt", "nOut := (<open> < nB);")]
    [InlineData("=", "Equal", "nOut := (<open> = nB);")]
    [InlineData("NE", "Ne", "nOut := (<open> <> nB);")]
    public void Infix_operators_and_comparisons(string type, string callType, string expected)
    {
        var box = Box(type, Open() + Operand("nB"), callType: callType);
        Assert.Contains(expected, GraphicalCodeRenderer.Render(Nwl(Network(Assign("nOut", box))))!);
    }

    [Fact]
    public void Open_named_pin_of_a_function_block_is_left_out()
    {
        var box = Box("TON", Operand("bA") + Open(), inputNames: ["IN", "PT"], instance: "fbTimer1", callType: "FunctionBlock");
        Assert.Contains("fbTimer1(IN := bA);  // TON", GraphicalCodeRenderer.Render(Nwl(Network(box)))!);
    }

    [Fact]
    public void Unknown_operator_call_type_is_marked()
        => Assert.Contains("(* CallType Zzz *)", GraphicalCodeRenderer.Render(Nwl(Network(Assign("x", Box("ODD", Operand("a"), callType: "Zzz")))))!);

    [Fact]
    public void Expression_operands_are_grouped_and_quotes_inside_values_are_kept()
    {
        var text = GraphicalCodeRenderer.Render(Nwl(Network(Assign("bQ", Box("AND", Operand("a OR b") + Operand("x[i + 1]") + Operand("fn(1, 2)"))))))!;
        Assert.Contains("bQ := ((a OR b) AND x[i + 1] AND fn(1, 2));", text);

        var quoted = GraphicalCodeRenderer.Render(Nwl(Network(Assign("sOut", Operand("'a''b'")))).Replace("'", "&quot;"))!;
        Assert.Contains("sOut := \"a\"\"b\";", quoted);
    }
}

public sealed class CfcRenderingTests
{
    private static string Cfc(string items) =>
        $"""<CFC><XmlArchive><Data><o xml:space="preserve" t="CFCImplementationObject"><o n="Items" t="CFCItemList"><l2 n="InnerList">{items}</l2></o></o></Data></XmlArchive></CFC>""";

    private static string Pin(string type, int id, bool negated = false, string setReset = "None") =>
        $"""<o t="{type}"><v n="Negated">{(negated ? "true" : "false")}</v><v n="SetReset">{setReset}</v><v n="Id">{id}L</v></o>""";

    private static string Input(int id, string text) =>
        $"""<o t="CFCInputElement">{Pin("CFCOutputPin", id + 1).Replace("<o t=", "<o n=\"Output\" t=")}<o n="Text" t="CFCText"><v n="Text">"{text}"</v></o><v n="Id">{id}L</v></o>""";

    private static string Output(int id, string text, bool negated = false, string setReset = "None") =>
        $"""<o t="CFCOutputElement">{Pin("CFCInputPinWithSetReset", id + 1, negated, setReset).Replace("<o t=", "<o n=\"Input\" t=")}<o n="Text" t="CFCText"><v n="Text">"{text}"</v></o><v n="Id">{id}L</v></o>""";

    private static string Box(int id, string type, string instance, string[] inNames, string[] outNames, bool[]? negatedOut = null, string kind = "Operator")
    {
        var inputs = string.Concat(inNames.Select((_, i) => $"""<o><v n="Negated">false</v><v n="SetReset">None</v><v n="Id">{id * 100 + i}L</v></o>"""));
        var outputs = string.Concat(outNames.Select((_, i) => $"""<o><v n="Negated">{(negatedOut?[i] == true ? "true" : "false")}</v><v n="SetReset">None</v><v n="Id">{id * 100 + 50 + i}L</v></o>"""));
        var texts = string.Concat(inNames.Concat(outNames).Append(type).Append(instance).Select(t => $"""<o><v n="Text">"{t}"</v></o>"""));
        return $"""<o t="CFCBoxElement"><o n="Inputs" t="CFCItemList"><l2 n="InnerList" cet="CFCInputPin">{inputs}</l2></o><o n="Outputs" t="CFCItemList"><l2 n="InnerList" cet="CFCOutputPin">{outputs}</l2></o><o n="Texts" t="CFCItemList"><l2 n="InnerList" cet="CFCText">{texts}</l2></o><v n="EnEno">false</v><v n="KindOfCall">{kind}</v><v n="Id">{id}L</v></o>""";
    }

    private static string Connect(int source, int dest) => $"""<o t="CFCConnection"><v n="SourcePinId">{source}L</v><v n="DestPinId">{dest}L</v></o>""";

    [Fact]
    public void Negated_box_output_set_reset_and_order_numbers()
    {
        var xml = Cfc(Input(1, "bA") + Box(5, "TON", "fbTimer1", ["IN"], ["Q"], [true], "FunctionBlock") + Connect(2, 500) +
                      Output(10, "bSet", setReset: "Set") + Connect(550, 11) + Output(20, "bReset", setReset: "Reset") + Connect(2, 21));
        var text = GraphicalCodeRenderer.Render(xml)!;
        Assert.Contains("fbTimer1(IN := bA);  // #1 TON", text);
        Assert.Contains("bSet S= NOT (fbTimer1.Q);  // #2", text);
        Assert.Contains("bReset R= bA;  // #3", text);
    }

    [Fact]
    public void Function_without_consumers_and_with_several_consumers_gets_a_statement()
    {
        var xml = Cfc(Input(1, "bA") + Input(3, "bB") + Box(5, "AND", "", ["", ""], [""]) + Connect(2, 500) + Connect(4, 501) +
                      Output(10, "bX") + Connect(550, 11) + Output(20, "bY") + Connect(550, 21) +
                      Box(6, "F_Send", "", [""], [""], kind: "Function") + Connect(2, 600));
        var text = GraphicalCodeRenderer.Render(xml)!;
        Assert.Contains("_b5 := (bA AND bB);", text);
        Assert.Contains("bX := _b5;", text);
        Assert.Contains("bY := _b5;", text);
        Assert.Contains("_b6 := F_Send(bA);", text);
    }

    [Fact]
    public void Multi_output_function_names_its_outputs()
    {
        var xml = Cfc(Input(1, "nRaw") + Box(5, "F_Split", "", ["nIn"], ["", "bErr"], kind: "Function") + Connect(2, 500) +
                      Output(10, "nVal") + Connect(550, 11) + Output(20, "bFault") + Connect(551, 21));
        var text = GraphicalCodeRenderer.Render(xml)!;
        Assert.Contains("_b5 := F_Split(nIn := nRaw, bErr => _b5_bErr);", text);
        Assert.Contains("nVal := _b5;", text);
        Assert.Contains("bFault := _b5_bErr;", text);
    }

    [Fact]
    public void Duplicate_pin_ids_and_double_connections_are_marked()
    {
        var xml = Cfc(Input(1, "bA") + Input(3, "bB") + Output(10, "bX") + Connect(2, 11) + Connect(4, 11) + Output(30, "bY").Replace("31L", "11L"));
        var text = GraphicalCodeRenderer.Render(xml)!;
        Assert.Contains("DOUBLE CONNECTION to pin 11", text);
        Assert.Contains("DUPLICATE PIN ID 11", text);
    }

    [Fact]
    public void Fan_out_chain_renders_in_linear_size()
    {
        // 22 stages, each AND reading the previous stage twice: inlining would double the text at every stage.
        var items = new System.Text.StringBuilder(Input(1, "bA"));
        var previous = 2;
        for (var stage = 1; stage <= 22; stage++)
        {
            var id = 10 + stage;
            items.Append(Box(id, "AND", "", ["", ""], [""])).Append(Connect(previous, id * 100)).Append(Connect(previous, id * 100 + 1));
            previous = id * 100 + 50;
        }
        items.Append(Output(5000, "bOut")).Append(Connect(previous, 5001));

        var text = GraphicalCodeRenderer.Render(Cfc(items.ToString()))!;
        Assert.True(text.Length < 3000, $"{text.Length} characters");
        Assert.Contains("bOut := (_b31 AND _b31);", text);
        Assert.Contains("_b12 := (_b11 AND _b11);", text);
    }

    [Fact]
    public void Very_long_views_are_cut_with_a_notice()
    {
        var items = new System.Text.StringBuilder();
        for (var i = 0; i < 9000; i++)
            items.Append(Input(i * 10 + 1, "bSource")).Append(Output(i * 10 + 5, $"bTargetWithAVeryLongName{i:D5}_AndMoreText_AndMoreText")).Append(Connect(i * 10 + 2, i * 10 + 6));
        var text = GraphicalCodeRenderer.Render(Cfc(items.ToString()))!;
        Assert.Contains("VIEW CUT", text);
        Assert.True(text.Length <= GraphicalCodeRenderer.MaxViewChars + 1000);
    }
}

/// <summary>
/// Coverage accounting: change any stored value that is not layout, identity or a cached declaration copy, and
/// the view changes; when only the footer changes, the footer names the field and the network (or CFC element).
/// </summary>
public sealed class GraphicalFieldFlipTests
{
    public static IEnumerable<object[]> Fixtures()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "RenderAudit");
        foreach (var file in Directory.GetFiles(dir, "*.xml").OrderBy(f => f, StringComparer.Ordinal))
            yield return [Path.GetFileName(file)];
    }

    private static string Flip(string value)
    {
        if (value == "true") return "false";
        if (value == "false") return "true";
        if (Regex.IsMatch(value, @"^-?\d+$")) return (long.Parse(value) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Regex.IsMatch(value, @"^-?\d+L$")) return (long.Parse(value[..^1]) + 1000) + "L";
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') return value.Length == 2 ? "\"flipped\"" : value[..^1] + "_flipped\"";
        return value.Length == 0 ? "flipped" : value + "Flipped";
    }

    private static string Location(XElement value)
    {
        foreach (var o in value.Ancestors("o"))
        {
            if (o.Parent is { } list && (string?)list.Attribute("n") == "NetworkList")
                return $"network {list.Elements("o").TakeWhile(e => e != o).Count() + 1}";
            if (o.Parent is { } items && (string?)items.Attribute("n") == "InnerList" && (string?)items.Parent?.Attribute("n") == "Items")
                return $"element {o.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value.TrimEnd('L')}";
        }
        return "";
    }

    /// <summary>
    /// The name of a function block input with nothing connected, or of a box output that ends the network: the view
    /// leaves such pins out on purpose, as the name carries no logic.
    /// </summary>
    private static bool IsNameOfUnconnectedPin(XElement value)
    {
        if (value.Parent is not { } names || (string?)names.Attribute("n") != "Names" || names.Parent is not { } param || param.Parent is not { } box)
            return false;
        var index = names.Elements().TakeWhile(e => e != value).Count();
        if ((string?)param.Attribute("n") == "InputParam")
        {
            var input = box.Elements("l2").FirstOrDefault(l => (string?)l.Attribute("n") == "InputItems")?.Elements().ElementAtOrDefault(index);
            var operand = input?.Descendants("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Operand");
            return box.Elements("v").Any(v => (string?)v.Attribute("n") == "CallType" && v.Value is "FunctionBlock" or "Program" or "Action")
                && input is not null && operand is not null && operand.Value is "\"\"" or "";
        }
        var output = box.Elements("o").FirstOrDefault(o => (string?)o.Attribute("n") == "OutputItems")?.Elements("l2").FirstOrDefault()?.Elements().ElementAtOrDefault(index);
        return output?.Name == "n" && (string?)box.Parent?.Attribute("n") == "NetworkItems";
    }

    private static (string Body, string Footer) Split(string view)
    {
        var at = view.IndexOf("(* NOT RENDERED:", StringComparison.Ordinal);
        return at < 0 ? (view, "") : (view[..at], view[at..]);
    }

    /// <summary>Built bodies for constructs the audit pairs do not have: EN and EXECUTE boxes, flag lists, named calls.</summary>
    public static IEnumerable<object[]> BuiltBodies()
    {
        var move = Box("MOVE", Operand("bLoad") + Operand("nNext"), inputNames: ["EN", ""], callType: "Move", en: true)
            .Replace("<l2 n=\"OutputItems\"><n /></l2>", "<l2 n=\"OutputItems\"><n /><o><v n=\"Operand\">\"nStep\"</v><o n=\"Flags\" t=\"Flags\"><v n=\"Flags\">0</v></o></o></l2>")
            .Replace("<l2 n=\"Names\"><v></v></l2></o><v n=\"CallType\"", "<l2 n=\"Names\"><v>ENO</v><v></v></l2></o><v n=\"CallType\"")
            .Replace("<v n=\"EN\">true</v>", "<v n=\"EN\">true</v><v n=\"ENO\">true</v>");
        var execute = Box("EXECUTE", Operand("bFirst"), inputNames: ["EN"], callType: "None", en: true)
            .Replace("<v n=\"EN\">true</v>", "<v n=\"EN\">true</v><v n=\"ProvidesSTSnippet\">true</v><o n=\"STSnippet\" t=\"STSnippet\"><o n=\"STSnippet\" t=\"STImplementationObject\"><o n=\"TextDocument\" t=\"TextDocument\"><a n=\"TextLines\" cet=\"TextLine\"><o><v n=\"Text\">\"bFirst := FALSE;\"</v></o></a></o></o></o>");
        var flagged = Assign("bQ", Box("AND", Operand("bA") + Box("OR", Operand("bC") + Operand("bD"), callType: "Or", id: "4L") + Operand("bB"), inputFlags: [0, 1, 16]), flags: 2);
        var timer = Box("TON", Operand("bA") + Operand(""), inputFlags: [1, 0], inputNames: ["IN", "PT"], instance: "fbTimer1", callType: "FunctionBlock");
        yield return ["EN and EXECUTE boxes", Nwl(Network(move, title: "Load"), Network(execute, label: "Lbl_Init"))];
        yield return ["flag lists and set coil", Nwl(Network(flagged))];
        yield return ["function block with an open pin", Nwl(Network(timer))];
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Every_field_flip_shows_in_the_view_or_is_named_in_the_footer(string fixture)
        => AssertEveryFlipShows(GraphicalRenderAuditTests.Fixture(fixture));

    [Theory]
    [MemberData(nameof(BuiltBodies))]
    public void Every_field_flip_of_a_built_body_shows(string what, string xml)
    {
        _ = what;
        AssertEveryFlipShows(xml);
    }

    private static void AssertEveryFlipShows(string xml)
    {
        var document = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        var values = document.Descendants("v").ToList();
        var before = GraphicalCodeRenderer.RenderView(xml)!;
        var failures = new List<string>();

        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (GraphicalCoverage.IsIgnored(value) || IsNameOfUnconnectedPin(value))
                continue;
            var original = value.Value;
            value.Value = Flip(original);
            var after = GraphicalCodeRenderer.RenderView(document.ToString(SaveOptions.DisableFormatting))!;
            value.Value = original;

            var field = GraphicalCoverage.FieldName(value);
            if (after.Text == before.Text)
            {
                failures.Add($"{field} ({original}) at #{i}: view unchanged");
                continue;
            }
            var (bodyBefore, footerBefore) = Split(before.Text);
            var (bodyAfter, footerAfter) = Split(after.Text);
            if (bodyBefore != bodyAfter)
                continue;
            var where = Location(value);
            var named = (footerBefore + footerAfter).Contains(field + "=", StringComparison.Ordinal) &&
                        (where.Length == 0 || (footerBefore + footerAfter).Contains(" in " + where, StringComparison.Ordinal));
            if (!named)
                failures.Add($"{field} ({original}) at #{i}: only the footer changed and it does not name the field and {where}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void An_unread_flag_is_named_with_its_field_value_and_network()
    {
        var terminator = """<o t="BoxTreeTerminator"><o n="Flags" t="Flags"><v n="Flags">16</v></o></o>""";
        var view = GraphicalCodeRenderer.RenderView(Nwl(Network(Assign("bQ", Operand("bA"))), Network(terminator + terminator)))!;
        Assert.Equal(2, view.NotRenderedCount);
        Assert.Contains("(* NOT RENDERED: 2 x BoxTreeTerminator.Flags=16 in network 2 *)", view.Text);
    }

    [Fact]
    public void Read_results_carry_the_count_for_the_body_and_for_one_network()
    {
        var terminator = """<o t="BoxTreeTerminator"><o n="Flags" t="Flags"><v n="Flags">8</v></o></o>""";
        var body = Nwl(Network(Assign("bQ", Operand("bA"))), Network(terminator));

        var whole = PlcCodeOutput.Shape("PRG_Main", "PROGRAM PRG_Main", body, new CodeReadOptions());
        Assert.Equal(1, whole.NotRenderedCount);
        Assert.Contains("in network 2", whole.ImplementationView);

        Assert.Equal(0, PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions(Network: "1")).NotRenderedCount);
        var second = PlcCodeOutput.Shape("PRG_Main", null, body, new CodeReadOptions(Network: "2", IncludeView: false));
        Assert.Equal(1, second.NotRenderedCount);
        Assert.Null(second.ImplementationView);
        Assert.Null(PlcCodeOutput.Shape("PRG_Main", null, "bQ := bA;", new CodeReadOptions()).NotRenderedCount);
    }

    [Fact]
    public void Layout_and_cached_fields_are_not_listed()
    {
        var operand = """<o t="BoxTreeOperand"><o n="Operand" t="Operand"><v n="Operand">"bA"</v><v n="Type">"BOOL"</v><v n="Comment">"text"</v><o n="Flags" t="Flags"><v n="Flags">0</v><v n="Fixed">true</v></o><v n="LValue">true</v><v n="Id">12L</v></o></o>""";
        var view = GraphicalCodeRenderer.RenderView(Nwl(Network(Assign("bQ", operand))))!;
        Assert.Equal(0, view.NotRenderedCount);
        Assert.DoesNotContain("NOT RENDERED", view.Text);
    }
}
