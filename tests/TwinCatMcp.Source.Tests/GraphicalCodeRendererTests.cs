using TwinCatMcp.Source;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// Small archives in the shape TwinCAT stores (taken from real FBD/LD/CFC POUs and a created SFC), one construct
/// each, so a change in how a construct renders is caught.
/// </summary>
public sealed class GraphicalCodeRendererTests
{
    private static string Nwl(string view, string networks) =>
        $"""<NWL><XmlArchive><Data><o xml:space="preserve" t="NWLImplementationObject"><v n="NetworkListComment">""</v><v n="DefaultViewMode">"{view}"</v><l2 n="NetworkList" cet="Network">{networks}</l2></o></Data></XmlArchive></NWL>""";

    private static string Network(string items, string title = "", string cet = "") =>
        $"""<o><v n="Comment">""</v><v n="Title">"{title}"</v><v n="Label">""</v><v n="OutCommented">false</v><l2 n="NetworkItems"{(cet.Length > 0 ? $" cet=\"{cet}\"" : "")}>{items}</l2></o>""";

    private static string Operand(string name, int flags = 0) =>
        $"""<v n="Operand">"{name}"</v><o n="Flags" t="Flags"><v n="Flags">{flags}</v></o>""";

    private static string BoxOperand(string name, int flags = 0) => $"""<o t="BoxTreeOperand"><o n="Operand" t="Operand">{Operand(name, flags)}</o></o>""";

    private static string Box(string type, string callType, string instance, string inputs, string[] inNames, string[] outNames, string outputItems, bool en = false) =>
        $"""<o t="BoxTreeBox"><v n="BoxType">"{type}"</v><o n="Instance" t="Operand">{(instance.Length > 0 ? $"<v n=\"Operand\">\"{instance}\"</v>" : "<n n=\"Operand\" />")}</o>""" +
        $"""<o n="OutputItems" t="OutputItemList"><l2 n="OutputItems">{outputItems}</l2></o><l2 n="InputItems">{inputs}</l2>""" +
        $"""<o n="InputParam" t="ParamList"><l2 n="Names">{string.Concat(inNames.Select(n => $"<v>{n}</v>"))}</l2></o>""" +
        $"""<o n="OutputParam" t="ParamList"><l2 n="Names">{string.Concat(outNames.Select(n => $"<v>{n}</v>"))}</l2></o>""" +
        $"""<v n="CallType" t="Operator">{callType}</v><v n="EN">{(en ? "true" : "false")}</v></o>""";

    private static string RValue(string node) => node.Insert(2, " n=\"RValue\"");

    [Fact]
    public void Fbd_function_block_call_and_set_reset_coils()
    {
        var andIn = Box("AND", "And", "", BoxOperand("IN") + BoxOperand("Q", flags: 1), [], [""], "<n />");
        var ton = Box("TON", "FunctionBlock", "LoTON", andIn + BoxOperand("TimeLO"), ["IN", "PT"], ["Q", "ET"], "<n /><o><v n=\"Operand\">\"tElapsed\"</v></o>");
        var set = $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand"><o>{Operand("Q", 2)}</o></l2></o>{RValue(ton)}</o>""";
        var reset = $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand"><o>{Operand("Q", 3)}</o></l2></o>{RValue(BoxOperand("bStop"))}</o>""";

        var text = GraphicalCodeRenderer.Render(Nwl("Fbd", Network(set, "Low phase") + Network(reset)))!;

        Assert.Contains("// ---- Network 1: Low phase", text);
        Assert.Contains("LoTON(IN := (IN AND NOT Q), PT := TimeLO);", text);
        Assert.Contains("tElapsed := LoTON.ET;", text);
        Assert.Contains("Q S= LoTON.Q;", text);
        Assert.Contains("Q R= bStop;", text);
    }

    [Fact]
    public void Ld_parallel_branch_and_shared_rung_condition()
    {
        var parallel = $"""<o t="BoxTreeParallel"><l2 n="Trees">{BoxOperand("bStart")}{BoxOperand("bRunning")}</l2></o>""";
        var rung = Box("AND", "And", "", parallel + BoxOperand("bStop", flags: 1), [], [""], "");
        var demux = $"""<o t="BoxTreeDemux"><v n="VarId">6</v>{rung.Insert(2, " n=\"Input\"")}</o>""";
        var shared = """<o n="RValue" t="BoxTreeDemux"><v n="VarId">6</v><n n="Input" /></o>""";
        var coil1 = $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand"><o>{Operand("bRunning")}</o></l2></o>{shared}</o>""";
        var coil2 = $"""<o t="BoxTreeAssign"><o n="OutputItems" t="OutputItemList"><l2 n="OutputItems" cet="Operand"><o>{Operand("bLamp", 1)}</o></l2></o>{shared}</o>""";

        var xml = Nwl("Ld", Network(demux + coil1 + coil2));

        Assert.Equal("LD", GraphicalCodeRenderer.LanguageOf(xml));
        var text = GraphicalCodeRenderer.Render(xml)!;
        Assert.Contains("_rung6 := ((bStart OR bRunning) AND NOT bStop);", text);
        Assert.Contains("bRunning := _rung6;", text);
        Assert.Contains("bLamp := NOT (_rung6);", text);
    }

    [Fact]
    public void Enable_box_and_execute_box_become_conditional_statements()
    {
        var move = Box("MOVE", "Move", "", BoxOperand("bLoad") + BoxOperand("nNext"), ["EN", ""], ["ENO", ""], "<n /><o><v n=\"Operand\">\"nStep\"</v></o>", en: true);
        var execute = Box("EXECUTE", "None", "", BoxOperand("bFirst"), ["EN"], ["ENO"], "<n />", en: true)
            .Replace("<v n=\"EN\">true</v>", "<v n=\"EN\">true</v><v n=\"ProvidesSTSnippet\">true</v><o n=\"STSnippet\" t=\"STSnippet\"><o n=\"STSnippet\" t=\"STImplementationObject\"><o n=\"TextDocument\" t=\"TextDocument\"><a n=\"TextLines\" cet=\"TextLine\"><o><v n=\"Text\">\"bFirst := FALSE;\"</v></o></a></o></o></o>");

        var text = GraphicalCodeRenderer.Render(Nwl("Fbd", Network(move) + Network(execute)))!;

        Assert.Contains("IF bLoad THEN\n    nStep := nNext;\nEND_IF", text.Replace("\r\n", "\n"));
        Assert.Contains("IF bFirst THEN\n    bFirst := FALSE;\nEND_IF", text.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Standalone_function_call_is_a_statement()
    {
        var call = Box("Sim_P2", "Function", "", "", [], [""], "<n />");
        Assert.Contains("Sim_P2();", GraphicalCodeRenderer.Render(Nwl("Fbd", Network(call))));
    }

    [Fact]
    public void Cfc_box_inputs_and_outputs_are_traced_through_connections()
    {
        const string xml = """
            <CFC><XmlArchive><Data><o xml:space="preserve" t="CFCImplementationObject"><o n="Items" t="CFCItemList"><l2 n="InnerList">
              <o t="CFCInputElement"><o n="Output" t="CFCOutputPin"><v n="Negated">false</v><v n="Id">2L</v></o><o n="Text" t="CFCText"><v n="Text">"bStart"</v></o><v n="Id">1L</v></o>
              <o t="CFCBoxElement">
                <o n="Inputs" t="CFCItemList"><l2 n="InnerList" cet="CFCInputPin"><o><v n="Negated">false</v><v n="Id">12L</v></o><o><v n="Negated">false</v><v n="Id">13L</v></o></l2></o>
                <o n="Outputs" t="CFCItemList"><l2 n="InnerList" cet="CFCOutputPin"><o><v n="Negated">false</v><v n="Id">15L</v></o></l2></o>
                <o n="Texts" t="CFCItemList"><l2 n="InnerList" cet="CFCText"><o><v n="Text">"IN"</v></o><o><v n="Text">""</v></o><o><v n="Text">"Q"</v></o><o><v n="Text">"TON"</v></o><o><v n="Text">"tonDelay"</v></o></l2></o>
                <v n="Id">22L</v>
              </o>
              <o t="CFCConnection"><v n="SourcePinId">2L</v><v n="DestPinId">12L</v></o>
              <o t="CFCOutputElement"><o n="Input" t="CFCInputPinWithSetReset"><v n="Negated">true</v><v n="Id">30L</v></o><o n="Text" t="CFCText"><v n="Text">"bIdle"</v></o></o>
              <o t="CFCConnection"><v n="SourcePinId">15L</v><v n="DestPinId">30L</v></o>
            </l2></o></o></Data></XmlArchive></CFC>
            """;

        var text = GraphicalCodeRenderer.Render(xml)!;

        Assert.Equal("CFC", GraphicalCodeRenderer.LanguageOf(xml));
        Assert.Contains("tonDelay(IN := bStart);", text);   // the unconnected second input is left out
        Assert.Contains("bIdle := NOT (tonDelay.Q);", text);
    }

    [Fact]
    public void Sfc_steps_transitions_and_jumps_are_outlined()
    {
        static string Attr(string guid, string type, string value) =>
            "<o><v n=\"AttributeId\">{" + guid + "}</v><o n=\"Value\" t=\"" + type + "\"><v n=\"Value\">\"" + value + "\"</v></o></o>";
        const string name = "38391c6d-6d4a-42f8-8ee7-9f45e5adafa8", initial = "6844a48e-46c2-4cc8-a185-a478f3b99cc0";
        var xml = "<SFC><XmlArchive><Data><o xml:space=\"preserve\" t=\"SFCImplementationObject\"><o n=\"Root\" t=\"SFCSegment\"><o n=\"ElementList\" t=\"SFCElementList\"><l2 n=\"InnerList\">" +
            $"<o t=\"SFCStep\"><n n=\"EmbeddedMainAction\" /><l2 n=\"Attributes\" cet=\"SFCAttribute\">{Attr(name, "StringValue", "Init")}{Attr(initial, "BoolValue", "TRUE")}</l2></o>" +
            $"<o t=\"SFCTransition\"><l2 n=\"Attributes\" cet=\"SFCAttribute\">{Attr(name, "StringValue", "bStart AND NOT bFault")}</l2></o>" +
            $"<o t=\"SFCStep\"><l2 n=\"Attributes\" cet=\"SFCAttribute\">{Attr(name, "StringValue", "Fill")}{Attr(initial, "BoolValue", "FALSE")}</l2></o>" +
            $"<o t=\"SFCJump\"><l2 n=\"Attributes\" cet=\"SFCAttribute\">{Attr(name, "StringValue", "Init")}</l2></o>" +
            "</l2></o></o></o></Data></XmlArchive></SFC>";

        var lines = GraphicalCodeRenderer.Render(xml)!.Replace("\r\n", "\n").TrimEnd().Split('\n');

        // The chart breaks a rule (the jump follows a step); the outline marks it under the jump.
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bStart AND NOT bFault", "STEP Fill", "  JUMP Init",
            "  (* VIOLATION: the jump to Init follows step Fill; a jump follows a transition. *)"], lines);
    }

    [Theory]
    [InlineData("IF a < b THEN x := 1; END_IF", null)]
    [InlineData("", null)]
    [InlineData("<NWL><XmlArchive/></NWL>", "FBD")]
    [InlineData("<SFC/>", "SFC")]
    public void Language_is_detected_from_the_body(string body, string? expected)
        => Assert.Equal(expected, GraphicalCodeRenderer.LanguageOf(body));

    [Fact]
    public void St_and_malformed_bodies_do_not_throw()
    {
        Assert.Null(GraphicalCodeRenderer.Render("x := 1;"));
        Assert.Contains("could not be parsed", GraphicalCodeRenderer.Render("<NWL><XmlArchive>"));
    }
}
