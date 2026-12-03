using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The CFC model and its semantic operations: each operation changes the view the way it says, passes the validator
/// against the stored body, allocates Ids and positions itself and writes XAE's lexical forms.
/// </summary>
public sealed class CfcEditorTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    private static string Fixture(string build = "3.1.4026.27") => File.ReadAllText(Path.Combine(Folder, build, "cfc-elements.xml"));

    /// <summary>The 4026 fixture with every element removed: a CFC body as XAE stores it, with nothing on it.</summary>
    private static string Empty()
    {
        var root = GraphicalXml.Parse(Fixture());
        var list = root.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && (string?)l.Parent?.Attribute("n") == "Items");
        list.RemoveNodes();
        // The TypeList then lists types nothing uses any more; XAE keeps it to the types used.
        var unused = CfcValidator.Validate(GraphicalXml.Serialize(root)).Where(v => v.Message.Contains("which the body does not use", StringComparison.Ordinal))
            .Select(v => Regex.Match(v.Message, "type '([^']+)'").Groups[1].Value).ToHashSet();
        root.Descendants("Type").Where(t => unused.Contains((string?)t.Attribute("n") ?? "")).Remove();
        return GraphicalXml.Serialize(root);
    }

    private const string Declaration = "PROGRAM PRG_Sample\r\nVAR\r\n    fbT2 : TON;\r\n    fbT3 : TON;\r\n    bX, bY, bZ, bOut : BOOL;\r\n    fbLib : FB_Library;\r\nEND_VAR";

    private static readonly PlcSymbolContext Symbols = new([Declaration],
        name => name.Equals("F_Scale", StringComparison.OrdinalIgnoreCase)
            ? "FUNCTION F_Scale : REAL\r\nVAR_INPUT\r\n    rIn : REAL;\r\n    rK : REAL;\r\nEND_VAR"
            : null);

    private static CfcEditResult Apply(string body, params CfcElementOperation[] ops) => CfcEditor.Apply(body, ops, Symbols, Declaration);

    private static string View(string body) => GraphicalCodeRenderer.Render(body)!;

    /// <summary>The validator, run as the write tools run it, accepts the edited body against the stored one.</summary>
    private static void AssertValid(string before, string after)
    {
        var check = CfcValidator.Check(before, after, null, Declaration);
        Assert.True(check.Refused.Count == 0, string.Join(" | ", check.Refused));
    }

    /// <summary>AND of bX and bY into bOut on an empty body.</summary>
    private static CfcEditResult AndChain(string? body = null) => Apply(body ?? Empty(),
        new("cfc_add_box", BoxType: "AND"),
        new("cfc_add_input", Text: "bX", DestElementId: "@1", DestPin: "1"),
        new("cfc_add_input", Text: "bY", DestElementId: "@1", DestPin: "2"),
        new("cfc_add_output", Text: "bOut", SourceElementId: "@1"));

    // ---- the model -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("3.1.4026.27")]
    [InlineData("3.1.4024.78")]
    public void The_model_reads_elements_pins_texts_and_execution_order_of_the_fixture(string build)
    {
        var doc = CfcDocument.Parse(Fixture(build));
        Assert.Equal(17, doc.Elements.Count);
        Assert.Empty(doc.Connections);
        var timer = doc.Elements.Single(e => e.Kind == CfcElementKind.Box && e.Text == "TON");
        Assert.Equal("fbT", timer.Instance);
        Assert.True(timer.EnEno);
        Assert.Equal(["EN", "IN", "PT"], timer.Inputs.Select(p => p.Name));
        Assert.Equal(["ENO", "Q", "ET"], timer.Outputs.Select(p => p.Name));
        Assert.Equal(1, timer.Order);
        Assert.Equal(0, doc.Elements.Single(e => e.Kind == CfcElementKind.Comment).Order);
        Assert.Equal(9, doc.Elements.Max(e => e.Order));
        Assert.Equal([7L, 8L], doc.Elements.Single(e => e.Text == "AND").Inputs.Select(p => p.Id));
        Assert.True(doc.Elements.Single(e => e.Text == "AND").Outputs[0].Negated);
        Assert.Equal(70, doc.NewId());
        Assert.Equal(71, doc.NewId());
    }

    [Fact]
    public void Id_allocation_skips_minus_one_and_the_sentinels()
    {
        var body = Fixture().Replace("<v n=\"Id\">69L</v>", "<v n=\"Id\">2147483646L</v>");
        var doc = CfcDocument.Parse(body);
        Assert.Equal(69, doc.NewId());
    }

    [Fact]
    public void A_body_that_is_not_CFC_is_refused()
    {
        Assert.Throws<ArgumentException>(() => CfcDocument.Parse("<NWL><XmlArchive /></NWL>"));
        Assert.Throws<ArgumentException>(() => CfcEditor.Apply("x := 1;", [new("cfc_add_box", BoxType: "AND")]));
    }

    // ---- each operation: view before and after, validator ----------------------------------------------------

    [Fact]
    public void Add_box_inputs_and_output_build_a_chain_that_renders_and_validates()
    {
        var before = Empty();
        var result = AndChain(before);
        Assert.Equal("(* empty CFC *)", View(before).Trim());
        Assert.Contains("bOut := (bX AND bY);  // #2", View(result.Body));
        Assert.DoesNotContain("NOT RENDERED", View(result.Body));
        AssertValid(before, result.Body);
        Assert.Empty(CfcValidator.Validate(result.Body, Declaration).Where(v => v.Action == GraphicalRuleAction.Enforce));
        Assert.Equal(4, result.NewElementIds.Count);
        Assert.Contains(result.Repairs, r => r.Contains("CFCConnection", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.StartsWith("added box AND with Id ", StringComparison.Ordinal) && n.Contains("execution #1", StringComparison.Ordinal));
    }

    [Fact]
    public void Add_box_builds_a_function_block_from_the_standard_table_and_checks_the_instance()
    {
        var before = AndChain().Body;
        var result = Apply(before,
            new("cfc_add_box", BoxType: "TON", Instance: "fbT2"),
            new("cfc_add_input", Text: "T#2S", DestElementId: "@1", DestPin: "PT"),
            new("cfc_add_output", Text: "bZ", SourceElementId: "@1", SourcePin: "Q"));
        var id = result.NewElementIds[0];
        var andBox = CfcDocument.Parse(before).Elements.Single(e => e.Text == "AND").Id;
        var connected = Apply(result.Body, new CfcElementOperation("cfc_connect", SourceElementId: andBox.ToString(), DestElementId: id.ToString(), DestPin: "IN"));

        Assert.DoesNotContain("fbT2", View(before));
        Assert.Contains("fbT2(PT := T#2S);  // #3 TON", View(result.Body));
        Assert.Contains("bZ := fbT2.Q;  // #4", View(result.Body));
        Assert.Contains("_b", View(connected.Body));
        Assert.Contains("fbT2(IN := _b", View(connected.Body));
        AssertValid(before, result.Body);
        AssertValid(result.Body, connected.Body);

        var undeclared = Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_add_box", BoxType: "TON", Instance: "fbMissing")));
        Assert.Contains("not declared", undeclared.Message);
        var wrongType = Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_add_box", BoxType: "TOF", Instance: "fbT2")));
        Assert.Contains("declared as TON", wrongType.Message);
        Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_add_box", BoxType: "TON")));
    }

    [Fact]
    public void Add_box_takes_a_project_function_and_marks_a_library_type_unchecked()
    {
        var before = Empty();
        var function = Apply(before,
            new("cfc_add_box", BoxType: "F_Scale"),
            new("cfc_add_input", Text: "rRaw", DestElementId: "@1", DestPin: "rIn"),
            new("cfc_add_input", Text: "2.5", DestElementId: "@1", DestPin: "rK"),
            new("cfc_add_output", Text: "rScaled", SourceElementId: "@1"));
        Assert.Contains("rScaled := F_Scale(rIn := rRaw, rK := 2.5);", View(function.Body));
        Assert.Empty(function.Unchecked);
        Assert.Contains("<v n=\"KindOfCall\" t=\"KindOfCall\">Function</v>", function.Body);

        var unknown = Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_add_box", BoxType: "FB_Library", Instance: "fbLib")));
        Assert.Contains("inputPins and outputPins", unknown.Message);
        var library = Apply(before, new CfcElementOperation("cfc_add_box", BoxType: "FB_Library", Instance: "fbLib", InputPins: ["xStart"], OutputPins: ["xDone", "nError"]));
        Assert.Single(library.Unchecked);
        Assert.Contains("fbLib();", View(library.Body));
    }

    [Fact]
    public void Operators_of_the_built_in_table_get_their_pin_count()
    {
        var body = Empty();
        foreach (var (type, count) in new[] { ("NOT", 1), ("SEL", 3), ("LIMIT", 3), ("MOVE", 1), ("MUX", 3), ("SUB", 2), ("GE", 2) })
        {
            var result = Apply(body, new CfcElementOperation("cfc_add_box", BoxType: type));
            var box = CfcDocument.Parse(result.Body).Find(result.NewElementIds[0])!;
            Assert.Equal(count, box.Inputs.Count);
            Assert.Single(box.Outputs);
            Assert.Equal("Operator", box.KindOfCall);
            Assert.All(box.Pins, p => Assert.Equal("", p.Name));
        }
        var wide = Apply(body, new CfcElementOperation("cfc_add_box", BoxType: "OR", InputCount: 4));
        Assert.Equal(4, CfcDocument.Parse(wide.Body).Find(wide.NewElementIds[0])!.Inputs.Count);
        Assert.Throws<ArgumentException>(() => Apply(body, new CfcElementOperation("cfc_add_box", BoxType: "SUB", InputCount: 3)));
    }

    [Fact]
    public void Connect_and_disconnect_show_in_the_view()
    {
        var before = AndChain().Body;
        var doc = CfcDocument.Parse(before);
        var bY = doc.Elements.Single(e => e.Kind == CfcElementKind.Input && e.Text == "bY");
        var and = doc.Elements.Single(e => e.Text == "AND");

        var cut = Apply(before, new CfcElementOperation("cfc_disconnect", DestElementId: and.Id.ToString(), DestPin: "2"));
        Assert.Contains("bOut := (bX AND (* unconnected *));", View(cut.Body));
        Assert.Contains("(* input bY, not connected *)", View(cut.Body));
        Assert.Equal(1, cut.RemovalCount);
        Assert.Single(cut.Removed);
        AssertValid(before, cut.Body);

        var again = Apply(cut.Body, new CfcElementOperation("cfc_connect", SourceElementId: bY.Id.ToString(), DestElementId: and.Id.ToString(), DestPin: "2"));
        Assert.Contains("bOut := (bX AND bY);", View(again.Body));
        AssertValid(cut.Body, again.Body);

        var twice = Assert.Throws<ArgumentException>(() => Apply(again.Body, new CfcElementOperation("cfc_connect", SourceElementId: bY.Id.ToString(), DestElementId: and.Id.ToString(), DestPin: "1")));
        Assert.Contains("already connected", twice.Message);
    }

    [Fact]
    public void Delete_element_takes_its_connections_and_lists_them()
    {
        var before = AndChain().Body;
        var and = CfcDocument.Parse(before).Elements.Single(e => e.Text == "AND");
        var result = Apply(before, new CfcElementOperation("cfc_delete_element", ElementId: and.Id.ToString()));
        Assert.Equal(4, result.RemovalCount);
        Assert.Equal(4, result.Removed.Count);
        Assert.Contains(result.Notes, n => n.Contains("with 3 connection(s)", StringComparison.Ordinal));
        Assert.Contains("bOut := (* unconnected *);", View(result.Body));
        Assert.DoesNotContain("AND", View(result.Body));
        AssertValid(before, result.Body);

        // The write guard refuses the same body without allowRemoval, and accepts it with the count.
        Assert.NotNull(GraphicalWriteGuard.Check(before, result.Body).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(before, result.Body, allowRemoval: result.RemovalCount).Refusal);
    }

    [Fact]
    public void Set_pin_negates_and_sets_or_resets()
    {
        var before = AndChain().Body;
        var doc = CfcDocument.Parse(before);
        var and = doc.Elements.Single(e => e.Text == "AND").Id.ToString();
        var output = doc.Elements.Single(e => e.Kind == CfcElementKind.Output).Id.ToString();

        var negated = Apply(before, new CfcElementOperation("cfc_set_pin", ElementId: and, Pin: "2", Negated: true));
        Assert.Contains("bOut := (bX AND NOT (bY));", View(negated.Body));
        var outNegated = Apply(before, new CfcElementOperation("cfc_set_pin", ElementId: and, Output: true, Negated: true));
        Assert.Contains("bOut := NOT ((bX AND bY));", View(outNegated.Body));
        var reset = Apply(before, new CfcElementOperation("cfc_set_pin", ElementId: output, SetReset: "reset"));
        Assert.Contains("bOut R= (bX AND bY);", View(reset.Body));
        AssertValid(before, negated.Body);
        AssertValid(before, outNegated.Body);
        AssertValid(before, reset.Body);

        Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_set_pin", ElementId: and, Pin: "1", SetReset: "set")));
    }

    [Fact]
    public void Set_text_renames_inputs_outputs_and_instances()
    {
        var before = Apply(AndChain().Body, new CfcElementOperation("cfc_add_box", BoxType: "TON", Instance: "fbT2")).Body;
        var doc = CfcDocument.Parse(before);
        var bX = doc.Elements.Single(e => e.Text == "bX").Id.ToString();
        var timer = doc.Elements.Single(e => e.Text == "TON").Id.ToString();

        var renamed = Apply(before,
            new("cfc_set_text", ElementId: bX, Text: "bZ"),
            new("cfc_set_text", ElementId: timer, Text: "fbT3"));
        Assert.Contains("bOut := (bZ AND bY);", View(renamed.Body));
        Assert.Contains("fbT3();", View(renamed.Body));
        AssertValid(before, renamed.Body);

        var boxType = Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_set_text", ElementId: doc.Elements.Single(e => e.Text == "AND").Id.ToString(), Text: "OR")));
        Assert.Contains("delete it and add a new box", boxType.Message);
    }

    [Fact]
    public void Move_changes_only_the_position()
    {
        var before = AndChain().Body;
        var and = CfcDocument.Parse(before).Elements.Single(e => e.Text == "AND").Id.ToString();
        var moved = Apply(before, new CfcElementOperation("cfc_move", ElementId: and, X: 50, Y: 30));
        Assert.Equal(View(before), View(moved.Body));
        Assert.Equal(GraphicalBody.Parse(before).SemanticFingerprint(), GraphicalBody.Parse(moved.Body).SemanticFingerprint());
        var differences = GraphicalBody.StrictDifferences(before, moved.Body);
        Assert.Single(differences);
        Assert.Contains("Bounds", differences[0]);
        Assert.Contains("\"50, 30, 0, 0\"", moved.Body);
        AssertValid(before, moved.Body);
    }

    [Fact]
    public void Execution_order_changes_show_in_the_view()
    {
        var before = Apply(AndChain().Body,
            new("cfc_add_box", BoxType: "TON", Instance: "fbT2"),
            new("cfc_add_output", Text: "bZ", SourceElementId: "@1", SourcePin: "Q")).Body;
        var doc = CfcDocument.Parse(before);
        var output = doc.Elements.Single(e => e.Text == "bZ");
        Assert.Contains("bZ := fbT2.Q;  // #4", View(before));

        var first = Apply(before, new CfcElementOperation("cfc_set_execution_order", ElementId: output.Id.ToString(), Order: 1));
        var lines = View(first.Body).Replace("\r\n", "\n").Split('\n');
        Assert.StartsWith("bZ := fbT2.Q;  // #1", lines.First(l => l.Contains("// #")));
        Assert.Contains("fbT2();  // #4 TON", View(first.Body));
        Assert.Contains(first.Notes, n => n.Contains("#4 -> #1", StringComparison.Ordinal));
        AssertValid(before, first.Body);
        Assert.Contains(CfcValidator.Validate(first.Body), v => v.Rule == "feedback");

        var flow = Apply(first.Body, new CfcElementOperation("cfc_set_execution_order", ByDataFlow: true));
        Assert.Contains("bZ := fbT2.Q;  // #4", View(flow.Body));
        Assert.DoesNotContain(CfcValidator.Validate(flow.Body), v => v.Rule == "feedback");
        Assert.Equal(GraphicalBody.Parse(before).SemanticFingerprint(), GraphicalBody.Parse(flow.Body).SemanticFingerprint());

        Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_set_execution_order", ElementId: doc.Elements.First(e => e.Kind == CfcElementKind.Input).Id.ToString(), Order: 1)));
    }

    [Fact]
    public void Data_flow_order_keeps_labels_jumps_and_returns_in_place()
    {
        // In the fixture the TON runs first; the output tEt it feeds runs later: already in data-flow order.
        var fixture = Fixture();
        var result = Apply(fixture, new CfcElementOperation("cfc_set_execution_order", ByDataFlow: true));
        Assert.Equal(View(fixture), View(result.Body));
        Assert.Contains(result.Notes, n => n.Contains("already follows", StringComparison.Ordinal));
    }

    // ---- legacy bodies and cfc_clean ------------------------------------------------------------------------

    private static string WithDanglingConnection()
        => BodyEdit.Apply(AndChain().Body, root =>
        {
            var list = root.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && (string?)l.Parent?.Attribute("n") == "Items");
            list.Add(XElement.Parse("""<o t="CFCConnection"><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" /><v n="SourcePinId">500L</v><v n="DestPinId">501L</v><v n="Id">502L</v></o>"""));
        });

    [Fact]
    public void A_legacy_body_with_dangling_connections_stays_editable()
    {
        var legacy = WithDanglingConnection();
        var result = Apply(legacy, new CfcElementOperation("cfc_add_input", Text: "bSpare"));
        Assert.Contains("(* input bSpare, not connected *)", View(result.Body));
        Assert.Contains(result.Warnings, w => w.StartsWith("Already in the stored body:", StringComparison.Ordinal) && w.Contains("500", StringComparison.Ordinal));
        Assert.Contains(CfcDocument.Parse(result.Body).Connections, c => c.SourcePinId == 500);
        // New Ids go above the dangling ones.
        Assert.True(result.NewElementIds[0] > 502);
    }

    [Fact]
    public void Clean_removes_dangling_connections_only_when_confirmed_and_alone()
    {
        var legacy = WithDanglingConnection();
        var unconfirmed = Assert.Throws<ArgumentException>(() => Apply(legacy, new CfcElementOperation("cfc_clean")));
        Assert.Contains("500 (no pin) -> 501 (no pin)", unconfirmed.Message);
        Assert.Throws<ArgumentException>(() => Apply(legacy, new("cfc_clean", Confirm: true), new("cfc_add_input", Text: "bA")));

        var cleaned = Apply(legacy, new CfcElementOperation("cfc_clean", Confirm: true));
        Assert.Empty(CfcDocument.Parse(cleaned.Body).Connections.Where(c => c.SourcePinId == 500));
        Assert.Equal(1, cleaned.RemovalCount);
        Assert.Single(cleaned.Removed);
        Assert.Equal(View(AndChain().Body), View(cleaned.Body));
        Assert.DoesNotContain(CfcValidator.Validate(cleaned.Body), v => v.Rule == "connection");
    }

    // ---- Ids, positions, lexical forms, stored shapes ------------------------------------------------------

    [Fact]
    public void New_parts_have_unique_ids_xae_lexical_forms_and_no_overlap()
    {
        var result = Apply(AndChain().Body,
            new("cfc_add_box", BoxType: "TON", Instance: "fbT2"),
            new("cfc_add_input", Text: "bZ", DestElementId: "@1", DestPin: "IN"),
            new("cfc_add_input", Text: "T#1S", DestElementId: "@1", DestPin: "PT"),
            new("cfc_add_output", Text: "bOut", SourceElementId: "@1", SourcePin: "Q"),
            new("cfc_add_box", BoxType: "OR"),
            new("cfc_add_input", Text: "bSpare"));
        var root = GraphicalXml.Parse(result.Body);
        var ids = root.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id").Select(v => v.Value).ToList();
        Assert.All(ids, id => Assert.Matches(@"^\d+L$", id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
        foreach (var bounds in root.Descendants("v").Where(v => (string?)v.Attribute("n") == "Bounds"))
            Assert.Matches(@"^""-?\d+, -?\d+, -?\d+, -?\d+""$", bounds.Value);

        var doc = CfcDocument.Parse(result.Body);
        var positions = doc.Elements.Select(e => e.Bounds!.Value).Select(b => (b.X, b.Y)).ToList();
        Assert.Equal(positions.Count, positions.Distinct().Count());

        // Inputs left of the box at the pin row, outputs to its right, the second box below the first.
        var timer = doc.Elements.Single(e => e.Text == "TON").Bounds!.Value;
        var t1s = doc.Elements.Single(e => e.Text == "T#1S").Bounds!.Value;
        var q = doc.Elements.Last(e => e.Text == "bOut").Bounds!.Value;
        var and = doc.Elements.Single(e => e.Text == "AND").Bounds!.Value;
        var or = doc.Elements.Single(e => e.Text == "OR").Bounds!.Value;
        Assert.True(t1s.X <= timer.X && t1s.Y == timer.Y + 3, $"{t1s} against {timer}");
        Assert.True(q.X > timer.X && q.Y == timer.Y + 2, $"{q} against {timer}");
        Assert.True(timer.Y > and.Y && or.Y > timer.Y + 3);
        AssertValid(AndChain().Body, result.Body);
    }

    [Fact]
    public void New_elements_follow_the_stored_shape_of_the_build()
    {
        foreach (var (build, pinType, extensible, feedback) in new[] { ("3.1.4026.27", "CFCInputPinWithSetReset", false, true), ("3.1.4024.78", "CFCInputPin", true, false) })
        {
            var result = Apply(Fixture(build), new("cfc_add_box", BoxType: "AND"), new("cfc_add_output", Text: "bOut", SourceElementId: "@1"));
            var doc = CfcDocument.Parse(result.Body);
            var output = doc.Find(result.NewElementIds[1])!;
            Assert.Equal(pinType, output.Inputs[0].Type);
            Assert.Equal(extensible, output.Inputs[0].X.Elements().Any(e => (string?)e.Attribute("n") == "IsExtensiblePin"));
            Assert.Equal(feedback, doc.Find(result.NewElementIds[0])!.X.Elements().Any(e => (string?)e.Attribute("n") == "IsFeedbackStart"));
            Assert.Null(GraphicalWriteGuard.Check(Fixture(build), result.Body).Refusal);
        }
        // With no box and no output in the body: the 3.1.4026.27 fields of the implementation object decide.
        var fresh = Apply(Empty(), new("cfc_add_box", BoxType: "AND"), new("cfc_add_output", Text: "bOut", SourceElementId: "@1"));
        Assert.Contains("IsFeedbackStart", fresh.Body);
        Assert.Contains("t=\"CFCInputPinWithSetReset\"", fresh.Body);
        // Without them the build is not known: the shapes every build reads (no IsFeedbackStart, a CFCInputPin).
        var unknown = BodyEdit.Apply(Empty(), root => root.Descendants().Where(e => (string?)e.Attribute("n") is "EditorConfiguration" or "AreElementsSpaceOptimized").Remove());
        var plain = Apply(unknown, new("cfc_add_box", BoxType: "AND"), new("cfc_add_output", Text: "bOut", SourceElementId: "@1"));
        Assert.DoesNotContain("IsFeedbackStart", plain.Body);
        Assert.DoesNotContain("CFCInputPinWithSetReset", plain.Body);
        Assert.Contains("<o n=\"Input\" t=\"CFCInputPin\">", plain.Body);
    }

    /// <summary>
    /// 3.1.4024.78 stores an output element's pin as CFCInputPin. A set written there was stored and built as a plain
    /// assignment (the per-operation E2E test), so the editor refuses it on that shape.
    /// </summary>
    [Fact]
    public void Set_or_reset_on_the_4024_output_pin_shape_is_refused()
    {
        var body = Apply(Fixture("3.1.4024.78"), new("cfc_add_box", BoxType: "AND"), new("cfc_add_output", Text: "bOut", SourceElementId: "@1"));
        var output = body.NewElementIds[1].ToString();
        var error = Assert.Throws<ArgumentException>(() => Apply(body.Body, new CfcElementOperation("cfc_set_pin", ElementId: output, SetReset: "set")));
        Assert.Contains("plain assignment", error.Message);
        Apply(body.Body, new CfcElementOperation("cfc_set_pin", ElementId: output, Negated: true));
    }

    [Fact]
    public void Unknown_references_and_pins_are_refused_with_the_choices()
    {
        var before = AndChain().Body;
        var and = CfcDocument.Parse(before).Elements.Single(e => e.Text == "AND").Id.ToString();
        Assert.Contains("no element has Id 999", Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_move", ElementId: "999", X: 1, Y: 1))).Message);
        Assert.Contains("has 2 input pin(s)", Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_set_pin", ElementId: and, Pin: "5", Negated: true))).Message);
        Assert.Contains("did not add an element", Assert.Throws<ArgumentException>(() => Apply(before, new CfcElementOperation("cfc_move", ElementId: "@1", X: 1, Y: 1))).Message);
        Assert.Contains("must be one of", Assert.Throws<ArgumentException>(() => CfcEditor.Normalize([new("cfc_frobnicate")])).Message);
    }

    // ---- size, mutations, truncation ------------------------------------------------------------------------

    [Fact]
    public void A_22_stage_fan_out_built_by_the_editor_renders_in_linear_size()
    {
        var body = Apply(Empty(), new CfcElementOperation("cfc_add_input", Text: "bA")).Body;
        var previous = CfcDocument.Parse(body).Elements.Single().Id;
        var lengths = new List<int>();
        for (var stage = 1; stage <= 22; stage++)
        {
            var result = Apply(body,
                new("cfc_add_box", BoxType: "AND"),
                new("cfc_connect", SourceElementId: previous.ToString(), DestElementId: "@1", DestPin: "1"),
                new("cfc_connect", SourceElementId: previous.ToString(), DestElementId: "@1", DestPin: "2"));
            body = result.Body;
            previous = result.NewElementIds[0];
            lengths.Add(View(body).Length);
        }
        body = Apply(body, new CfcElementOperation("cfc_add_output", Text: "bOut", SourceElementId: previous.ToString())).Body;
        var view = View(body);
        Assert.True(view.Length < 3000, $"{view.Length} characters");
        Assert.Matches(@"bOut := \(_b\d+ AND _b\d+\);", view);
        // Each stage adds about the same amount of text.
        Assert.True(lengths[^1] - lengths[^2] < 2 * (lengths[1] - lengths[0]) + 20);
    }

    /// <summary>The structural faults of plan section 4.3, each applied to a body the editor built.</summary>
    public static IEnumerable<(string Name, Action<XElement> Mutate)> Mutations()
    {
        static XElement ById(XElement r, long id) => r.Descendants("o").First(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == id + "L"));
        static XElement Items(XElement r) => r.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && (string?)l.Parent?.Attribute("n") == "Items");
        static CfcDocument Doc(XElement r) => CfcDocument.Parse(GraphicalXml.Serialize(r));
        // Two pins with one Id (an Id shared by an element and a text XAE accepts unchanged: a warning).
        yield return ("duplicate pin Id", r => BodyEdit.Field(ById(r, Doc(r).Elements.Single(e => e.Text == "bY").Outputs[0].Id), "Id").Value = Doc(r).Elements.Single(e => e.Text == "bX").Outputs[0].Id + "L");
        yield return ("Id without L", r => BodyEdit.Field(ById(r, Doc(r).Elements.Single(e => e.Text == "bY").Id), "Id").Value = "77");
        yield return ("connection from an input pin", r =>
        {
            var c = Doc(r).Connections[0];
            BodyEdit.Field(ById(r, c.Id), "SourcePinId").Value = c.DestPinId + "L";
        });
        yield return ("connection into an output pin", r =>
        {
            var d = Doc(r);
            BodyEdit.Field(ById(r, d.Connections[0].Id), "DestPinId").Value = d.Elements.Single(e => e.Text == "AND").Outputs[0].Id + "L";
        });
        yield return ("second connection into an input", r =>
        {
            var d = Doc(r);
            var bX = d.Elements.Single(e => e.Text == "bX").Outputs[0].Id;
            var and = d.Elements.Single(e => e.Text == "AND").Inputs[1].Id;
            Items(r).Add(XElement.Parse($"""<o t="CFCConnection"><v n="Bounds">"0, 0, 0, 0"</v><n n="ElementGroupId" /><v n="SourcePinId">{bX}L</v><v n="DestPinId">{and}L</v><v n="Id">900L</v></o>"""));
        });
        yield return ("box text removed", r => BodyEdit.List(BodyEdit.Field(ById(r, Doc(r).Elements.Single(e => e.Text == "AND").Id), "Texts"), "InnerList").Elements().First().Remove());
        yield return ("wrong TypeList GUID", r => r.Descendants("Type").First(t => (string?)t.Attribute("n") == "CFCConnection").Value = "{00000000-0000-0000-0000-000000000000}");
        yield return ("Bounds of three numbers", r => BodyEdit.Field(ById(r, Doc(r).Elements.Single(e => e.Text == "AND").Id), "Bounds").Value = "\"1, 2, 3\"");
        // A pin with a position XAE stores and builds unchanged (a warning); a connection from a pin that does not exist is refused.
        yield return ("connection from a pin that does not exist", r => BodyEdit.Field(ById(r, Doc(r).Connections[0].Id), "SourcePinId").Value = "4445L");
        yield return ("connection to a pin that does not exist", r => BodyEdit.Field(ById(r, Doc(r).Connections[0].Id), "DestPinId").Value = "4444L");
    }

    [Fact]
    public void At_least_nine_of_ten_structural_faults_and_truncation_are_refused()
    {
        var body = AndChain().Body;
        var missed = new List<string>();
        var mutations = Mutations().ToList();
        Assert.Equal(10, mutations.Count);
        foreach (var (name, mutate) in mutations)
        {
            var mutated = BodyEdit.Apply(body, mutate);
            Assert.NotEqual(body, mutated);
            // A fault the server repairs (a wrong TypeList GUID) is caught too: the repaired body is what gets written.
            var check = GraphicalWriteGuard.Check(body, mutated, declaration: Declaration);
            if (check.Refusal is null && check.Repairs.Count == 0)
                missed.Add(name);
        }
        Assert.True(missed.Count == 0, "not refused: " + string.Join(", ", missed));

        // Truncation passes every structural rule; the removal guard catches it.
        var truncated = BodyEdit.Apply(body, r =>
        {
            var items = r.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && (string?)l.Parent?.Attribute("n") == "Items");
            foreach (var item in items.Elements().Reverse().Take(2).ToList())
                item.Remove();
        });
        var truncation = CfcValidator.Check(body, truncated);
        Assert.Empty(truncation.Refused);
        Assert.True(truncation.Removal.Blocked);
        Assert.Contains("allowRemoval", GraphicalWriteGuard.Check(body, truncated).Refusal);
    }
}

/// <summary>The CFC renderer leftovers of plan section 5 (items 13 to 16) on bodies XAE stored and small synthetic ones.</summary>
public sealed class CfcRendererTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    private static string Fixture(string build) => File.ReadAllText(Path.Combine(Folder, build, "cfc-elements.xml"));

    private static string Cfc(string items) =>
        $"""<CFC><XmlArchive><Data><o xml:space="preserve" t="CFCImplementationObject"><o n="Items" t="CFCItemList"><l2 n="InnerList">{items}</l2></o></o></Data></XmlArchive></CFC>""";

    private static string PinXml(string type, int id, bool negated = false, string? name = null) =>
        $"""<o{(name is null ? "" : $" n=\"{name}\"")} t="{type}"><v n="Negated">{(negated ? "true" : "false")}</v><v n="SetReset">None</v><v n="Id">{id}L</v></o>""";

    private static string Input(int id, string text, bool negated = false) =>
        $"""<o t="CFCInputElement">{PinXml("CFCOutputPin", id + 1, negated, "Output")}<o n="Text" t="CFCText"><v n="Text">"{text}"</v></o><v n="Id">{id}L</v></o>""";

    private static string Output(int id, string text) =>
        $"""<o t="CFCOutputElement">{PinXml("CFCInputPinWithSetReset", id + 1, name: "Input")}<o n="Text" t="CFCText"><v n="Text">"{text}"</v></o><v n="Id">{id}L</v></o>""";

    private static string Element(string type, int id, string text, string pins) =>
        $"""<o t="{type}">{pins}<o n="Text" t="CFCText"><v n="Text">"{text}"</v></o><v n="Id">{id}L</v></o>""";

    private static string Connect(int source, int dest) => $"""<o t="CFCConnection"><v n="SourcePinId">{source}L</v><v n="DestPinId">{dest}L</v></o>""";

    [Theory]
    [InlineData("3.1.4026.27")]
    [InlineData("3.1.4024.78")]
    public void The_fixture_with_every_element_kind_has_nothing_left_unrendered(string build)
    {
        var view = GraphicalCodeRenderer.RenderView(Fixture(build))!;
        Assert.Equal(0, view.NotRenderedCount);
        Assert.DoesNotContain("NOT RENDERED", view.Text);
        Assert.Contains("(* input T#1S, not connected *)", view.Text);
        Assert.Contains("(* output Out1 NOT, not connected *)", view.Text);
        Assert.Contains("fbT(); (* EN not connected *)  // #1 TON", view.Text);
        Assert.DoesNotContain("KindOfCall None", view.Text);
        Assert.DoesNotContain("pin layout not verified", view.Text);
    }

    [Fact]
    public void A_negated_box_output_shows_where_it_is_used_and_on_the_box_when_open()
    {
        const string box =
            """<o t="CFCBoxElement"><o n="Inputs" t="CFCItemList"><l2 n="InnerList" cet="CFCInputPin"><o><v n="Negated">false</v><v n="SetReset">None</v><v n="Id">11L</v></o><o><v n="Negated">false</v><v n="SetReset">None</v><v n="Id">12L</v></o></l2></o>""" +
            """<o n="Outputs" t="CFCItemList"><l2 n="InnerList" cet="CFCOutputPin"><o><v n="Negated">true</v><v n="SetReset">None</v><v n="Id">13L</v></o></l2></o>""" +
            """<o n="Texts" t="CFCItemList"><l2 n="InnerList" cet="CFCText"><o><v n="Text">""</v></o><o><v n="Text">""</v></o><o><v n="Text">""</v></o><o><v n="Text">"AND"</v></o><o><v n="Text">""</v></o></l2></o>""" +
            """<v n="EnEno">false</v><v n="KindOfCall">Operator</v><v n="Id">10L</v></o>""";
        var used = GraphicalCodeRenderer.Render(Cfc(Input(1, "bA") + Input(3, "bB") + box + Connect(2, 11) + Connect(4, 12) + Output(20, "bQ") + Connect(13, 21)))!;
        Assert.Contains("bQ := NOT ((bA AND bB));", used);
        var open = GraphicalCodeRenderer.Render(Cfc(Input(1, "bA") + Input(3, "bB") + box + Connect(2, 11) + Connect(4, 12)))!;
        Assert.Contains("_b10 := (bA AND bB); (* output out1 NOT, not connected *)", open);
    }

    [Fact]
    public void Unconnected_input_elements_are_listed_with_their_text_and_modifiers()
    {
        var view = GraphicalCodeRenderer.RenderView(Cfc(Input(1, "bSpare", negated: true) + Input(3, "bUsed") + Output(10, "bQ") + Connect(4, 11)))!;
        Assert.Contains("(* input bSpare, not connected, NOT *)", view.Text);
        Assert.DoesNotContain("input bUsed", view.Text);
        Assert.Contains("bQ := bUsed;", view.Text);
        Assert.Equal(0, view.NotRenderedCount);

        // A connection TwinCAT stored to a pin that no longer exists.
        var dangling = GraphicalCodeRenderer.RenderView(Cfc(Input(1, "bLost") + Connect(2, 77)))!;
        Assert.Contains("(* input bLost, its connection goes to pin 77, which does not exist *)", dangling.Text);
        Assert.Equal(0, dangling.NotRenderedCount);
    }

    [Fact]
    public void Signals_are_resolved_through_connection_marks()
    {
        var source = Element("CFCConnectionMarkSource", 20, "M1", PinXml("CFCInputPin", 21, name: "Input"));
        var sink = Element("CFCConnectionMarkSink", 22, "M1", PinXml("CFCOutputPin", 23, name: "Output"));
        var view = GraphicalCodeRenderer.RenderView(Cfc(Input(1, "bA") + source + Connect(2, 21) + sink + Output(30, "bOut") + Connect(23, 31)))!;
        Assert.Contains("bOut := bA;", view.Text);
        Assert.Contains("(* connection mark M1 = bA *)", view.Text);
        Assert.Equal(0, view.NotRenderedCount);

        var orphan = GraphicalCodeRenderer.Render(Cfc(sink + Output(30, "bOut") + Connect(23, 31)))!;
        Assert.Contains("no source mark with this name", orphan);
    }

    [Fact]
    public void The_generic_placeholder_prints_the_element_text_and_its_resolved_input()
    {
        var unknown = Element("CFCSomethingNew", 20, "Selector1", PinXml("CFCInputPin", 21, name: "Input") + PinXml("CFCOutputPin", 22, name: "Output"));
        var view = GraphicalCodeRenderer.Render(Cfc(Input(1, "bA") + unknown + Connect(2, 21) + Output(30, "bOut") + Connect(22, 31)))!;
        Assert.Contains("(* unrendered CFCSomethingNew Selector1 from bA *)  // #1", view);
        Assert.Contains("bOut := (* from CFCSomethingNew Selector1 20 *);", view);
    }

    [Fact]
    public void En_and_eno_of_a_box_built_by_the_editor()
    {
        var symbols = new PlcSymbolContext(["PROGRAM P\r\nVAR\r\n    fbT2 : TON;\r\nEND_VAR"]);
        var empty = GraphicalXml.Parse(Fixture("3.1.4026.27"));
        empty.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && (string?)l.Parent?.Attribute("n") == "Items").RemoveNodes();
        var result = CfcEditor.Apply(GraphicalXml.Serialize(empty), [
            new("cfc_add_box", BoxType: "TON", Instance: "fbT2", EnEno: true),
            new("cfc_add_input", Text: "bEnable", DestElementId: "@1", DestPin: "EN"),
            new("cfc_add_input", Text: "bStart", DestElementId: "@1", DestPin: "IN"),
            new("cfc_add_output", Text: "bRan", SourceElementId: "@1", SourcePin: "ENO"),
            new("cfc_add_output", Text: "bDone", SourceElementId: "@1", SourcePin: "Q"),
        ], symbols);
        var view = GraphicalCodeRenderer.Render(result.Body)!;
        Assert.Contains("IF bEnable THEN fbT2(IN := bStart); END_IF;  // #1 TON", view);
        Assert.Contains("bRan := bEnable (* ENO of fbT2 *);", view);
        Assert.Contains("bDone := fbT2.Q;", view);
        var texts = CfcDocument.Parse(result.Body).Elements.First(e => e.Kind == CfcElementKind.Box).Pins.Select(p => p.Name);
        Assert.Equal(["EN", "IN", "PT", "ENO", "Q", "ET"], texts);
    }
}
