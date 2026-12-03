using System.Xml.Linq;
using Xunit;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The semantic operations of edit_plc_network_elements (<see cref="NwlEditor"/>): each one changes the view the way
/// it says, leaves the rest alone, and gives a body the write checks accept. Bodies are the XAE fixtures of
/// docs/GRAPHICAL_PROBES.md (section 6) and small synthetic ones.
/// </summary>
public sealed class NwlEditorTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27");

    /// <summary>LD: n1 jump to lblSkip when bA; n2 bOut1 := bB AND NOT bC (AND box 20L, InputFlags list, Types BOOL); n3 label lblSkip, bOut2 S= bD; n4 return.</summary>
    private static string Ld => File.ReadAllText(Path.Combine(Folder, "ld-jump-label-return.xml"));

    /// <summary>FBD: n1 jump to lblSkip when bA; n2 TON fbT with EN (box 9L, PT operand 17L), bOut1 := Q; n3 label lblSkip, return when bD. Types empty.</summary>
    private static string Fbd => File.ReadAllText(Path.Combine(Folder, "fbd-jump-label-return-eneno.xml"));

    private static NwlElementOperation Op(string operation) => new(operation);

    private static NwlEditResult Apply(string body, params NwlElementOperation[] operations) => Apply(body, null, operations);

    private static NwlEditResult Apply(string body, PlcSymbolContext? symbols, params NwlElementOperation[] operations)
        => NwlEditor.Apply(body, NwlEditor.Normalize(operations), symbols);

    /// <summary>The write checks on the result: no refusal (and the removal count when one is expected).</summary>
    private static GraphicalWriteCheck Accepted(string before, NwlEditResult result, int? allowRemoval = null)
    {
        var check = GraphicalWriteGuard.Check(before, result.Body, result.Scope, allowRemoval);
        Assert.True(check.Refusal is null, check.Refusal);
        return check;
    }

    private static string View(string body) => GraphicalCodeRenderer.Render(body)!;

    private static XElement Element(string body, string id)
        => GraphicalXml.Parse(body).Descendants("o").Single(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == id));

    private static string? Value(XElement o, string name) => o.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == name) is { Name.LocalName: "v" } v ? v.Value : null;

    private static int Flags(XElement o) => int.Parse(Value(o.Elements("o").First(e => (string?)e.Attribute("n") == "Flags"), "Flags")!);

    private static PlcSymbolContext Declared(string declaration, Func<string, string?>? find = null) => new([declaration], find);

    // ---- list ----

    [Fact]
    public void ListElements_gives_the_ids_of_boxes_pins_and_coils()
    {
        var elements = NwlEditor.ListElements(Ld);
        Assert.Contains(elements, e => e is { Id: "20L", Kind: "box", Name: "AND", Network: 2 });
        Assert.Contains(elements, e => e.Id == "17L" && e.Kind == "operand" && e.Name == "bC" && e.Detail.Contains("input 2") && e.Detail.Contains("negated"));
        Assert.Contains(elements, e => e is { Id: "26L", Kind: "coil (set)", Name: "bOut2" });
        Assert.Contains(elements, e => e is { Id: "12L", Kind: "jump", Name: "lblSkip" });
        Assert.All(NwlEditor.ListElements(Ld, "2"), e => Assert.Equal(2, e.Network));
    }

    // ---- operands ----

    [Fact]
    public void Rename_one_operand_with_a_cached_type_needs_the_type()
    {
        var error = Assert.Throws<ArgumentException>(() => Apply(Ld, Op("rename_operand") with { ElementId = "15L", NewName = "bNew" }));
        Assert.Contains("BOOL", error.Message);

        var result = Apply(Ld, Declared("PROGRAM P VAR bNew : BOOL; END_VAR"), Op("rename_operand") with { ElementId = "15L", NewName = "bNew" });
        Assert.Contains("bOut1 := (bNew AND NOT bC);", View(result.Body));
        Assert.DoesNotContain("bOut1 := bB", View(result.Body));
        Assert.Equal("\"BOOL\"", Value(Element(result.Body, "15L"), "Type"));
        Assert.Equal(new GraphicalEditScope("replace", 2), result.Scope);
        Accepted(Ld, result);
    }

    [Fact]
    public void Rename_updates_the_cached_type_from_the_declaration_or_the_given_type()
    {
        var fromDeclaration = Apply(Ld, Declared("PROGRAM P VAR iNew : INT; END_VAR"), Op("rename_operand") with { ElementId = "15L", NewName = "iNew" });
        Assert.Equal("\"INT\"", Value(Element(fromDeclaration.Body, "15L"), "Type"));
        Assert.Contains(fromDeclaration.Notes, n => n.Contains("BOOL set to INT"));

        var given = Apply(Ld, Op("rename_operand") with { ElementId = "15L", NewName = "GVL.bOther", Type = "BOOL" });
        Assert.Contains("(GVL.bOther AND NOT bC)", View(given.Body));
        Accepted(Ld, given);
    }

    [Fact]
    public void Rename_across_the_body_renames_every_use_and_leaves_labels()
    {
        var result = Apply(Fbd, Op("rename_operand") with { OldName = "bA", NewName = "bStart" });
        var view = View(result.Body);
        Assert.Contains("IF bStart THEN JMP lblSkip; END_IF;", view);
        Assert.DoesNotContain("bA", view);
        Assert.Contains("lblSkip", view);
        Accepted(Fbd, result);

        var members = Apply(Fbd, Op("rename_operand") with { OldName = "fbT", NewName = "fbDelay" });
        Assert.Contains("fbDelay(", View(members.Body));
        Assert.Throws<ArgumentException>(() => Apply(Fbd, Op("rename_operand") with { OldName = "bMissing", NewName = "bX" }));
    }

    [Fact]
    public void Rename_of_a_path_keeps_the_member()
    {
        Assert.Equal("fbB.Q", NwlEditor.RenamedPath("fbA.Q", "fbA", "fbB"));
        Assert.Equal("arrB[2]", NwlEditor.RenamedPath("arrA[2]", "arrA", "arrB"));
        Assert.Null(NwlEditor.RenamedPath("fbAB.Q", "fbA", "fbB"));
    }

    [Fact]
    public void Set_operand_text_changes_a_literal()
    {
        var result = Apply(Fbd, Op("set_operand_text") with { ElementId = "17L", Text = "T#2S" });
        Assert.Contains("PT := T#2S", View(result.Body));
        Assert.DoesNotContain("T#1S", View(result.Body));
        Accepted(Fbd, result);
        Assert.Throws<ArgumentException>(() => Apply(Fbd, Op("set_operand_text") with { ElementId = "5L", Text = "lblOther" }));
    }

    // ---- pin modifiers ----

    [Fact]
    public void Set_pin_modifier_on_a_variable_input_uses_the_operand_flag()
    {
        var result = Apply(Ld, Op("set_pin_modifier") with { ElementId = "20L", Pin = 1, Modifier = "negated" });
        Assert.Contains("bOut1 := (NOT bB AND NOT bC);", View(result.Body));
        Assert.Equal(1, Flags(Element(result.Body, "15L")));
        AssertOneEncoding(result.Body);
        Accepted(Ld, result);

        var cleared = Apply(Ld, Op("set_pin_modifier") with { ElementId = "20L", Pin = 2, Modifier = "none" });
        Assert.Contains("bOut1 := (bB AND bC);", View(cleared.Body));
        Accepted(Ld, cleared, allowRemoval: 1);

        var rising = Apply(Ld, Op("set_pin_modifier") with { ElementId = "20L", Pin = 2, Modifier = "rising" });
        Assert.Contains("bOut1 := (bB AND R_EDGE(bC));", View(rising.Body));
        Assert.Equal(16, Flags(Element(rising.Body, "17L")));
    }

    [Fact]
    public void Set_pin_modifier_moves_an_input_flags_negation_to_the_operand()
    {
        // The other encoding: InputFlags entry 1 on pin 1. The operation must leave only one.
        var root = GraphicalXml.Parse(Ld);
        var box = root.Descendants("o").Single(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == "20L"));
        var slot = box.Elements("l2").Single(l => (string?)l.Attribute("n") == "InputFlags").Elements("o").First();
        slot.Elements("v").First(v => (string?)v.Attribute("n") == "Flags").Value = "1";
        var body = GraphicalXml.Serialize(root);
        Assert.Contains("NOT (bB)", View(body));

        var result = Apply(body, Op("set_pin_modifier") with { ElementId = "20L", PinName = null, Pin = 1, Modifier = "falling" });
        Assert.Contains("bOut1 := (F_EDGE(bB) AND NOT bC);", View(result.Body));
        Assert.DoesNotContain("NOT (bB)", View(result.Body));
        Assert.Equal(32, Flags(Element(result.Body, "15L")));
        AssertOneEncoding(result.Body);
    }

    [Fact]
    public void Set_pin_modifier_on_a_box_input_uses_the_feeding_box_flag()
    {
        var body = Complete(Nwl(Network(Assign("bOut", Box("AND", Box("OR", Operand("bA") + Operand("bB"), callType: "Or", id: "5L") + Operand("bC"), inputFlags: [0, 0], id: "6L")))));
        var andId = NwlEditor.ListElements(body).Single(e => e.Kind == "box" && e.Name == "AND").Id;
        var orId = NwlEditor.ListElements(body).Single(e => e.Kind == "box" && e.Name == "OR").Id;
        var result = Apply(body, Op("set_pin_modifier") with { ElementId = andId, Pin = 1, Modifier = "negated" });
        Assert.Contains("bOut := (NOT ((bA OR bB)) AND bC);", View(result.Body));
        Assert.Equal(1, Flags(Element(result.Body, orId)));
        AssertOneEncoding(result.Body);
        Accepted(body, result);
    }

    [Fact]
    public void Set_pin_modifier_in_LD_refuses_an_edge_on_a_box_fed_pin()
    {
        // The box-node encoding was measured in FBD only; the LD export drops an edge on a box node.
        var body = Complete(Nwl(Network(Assign("bOut", Box("AND", Box("OR", Operand("bA") + Operand("bB"), callType: "Or", id: "5L") + Operand("bC"), inputFlags: [0, 0], id: "6L")))))
            .Replace("\"Fbd\"", "\"Ld\"");
        var andId = NwlEditor.ListElements(body).Single(e => e.Kind == "box" && e.Name == "AND").Id;
        var error = Assert.Throws<ArgumentException>(() => Apply(body, Op("set_pin_modifier") with { ElementId = andId, Pin = 1, Modifier = "rising" }));
        Assert.Contains("LD", error.Message);

        // Both builds compile the negation in the feeding box's Flags; only the 3.1.4024 LD export hides it (a note).
        var negated = Apply(body, Op("set_pin_modifier") with { ElementId = andId, Pin = 1, Modifier = "negated" });
        Assert.Contains(negated.Notes, n => n.Contains("3.1.4024 LD PLCopen export"));
        var on4026 = NwlEditor.Apply(body, NwlEditor.Normalize([Op("set_pin_modifier") with { ElementId = andId, Pin = 1, Modifier = "negated" }]), null, 4026);
        Assert.DoesNotContain(on4026.Notes, n => n.Contains("export"));
        Assert.Equal(negated.Body, on4026.Body);

        // A pin fed by a variable keeps the operand encoding in LD.
        var operand = Apply(body, Op("set_pin_modifier") with { ElementId = andId, Pin = 2, Modifier = "rising" });
        Assert.Contains("R_EDGE(bC)", View(operand.Body));
    }

    [Fact]
    public void Set_pin_modifier_by_pin_name_and_never_both_encodings_on_every_pin()
    {
        var result = Apply(Fbd, Op("set_pin_modifier") with { ElementId = "9L", PinName = "IN", Modifier = "negated" });
        Assert.Contains("IN := NOT bC", View(result.Body));
        Assert.Throws<ArgumentException>(() => Apply(Fbd, Op("set_pin_modifier") with { ElementId = "9L", PinName = "XX", Modifier = "negated" }));
        foreach (var modifier in new[] { "none", "negated", "rising", "falling" })
        {
            for (var pin = 1; pin <= 2; pin++)
                AssertOneEncoding(Apply(Ld, Op("set_pin_modifier") with { ElementId = "20L", Pin = pin, Modifier = modifier }).Body);
        }
    }

    /// <summary>No box input has a modifier both in its InputFlags entry and on the item that feeds it.</summary>
    private static void AssertOneEncoding(string body)
    {
        const int bits = NwlFlags.ModifierMask | NwlFlags.RisingEdgeBit | NwlFlags.FallingEdgeBit;
        foreach (var box in GraphicalXml.Parse(body).Descendants("o").Where(o => Value(o, "BoxType") is not null))
        {
            var flags = box.Elements("l2").FirstOrDefault(l => (string?)l.Attribute("n") == "InputFlags")?.Elements().ToList();
            var inputs = box.Elements("l2").First(l => (string?)l.Attribute("n") == "InputItems").Elements().ToList();
            for (var i = 0; i < Math.Min(flags?.Count ?? 0, inputs.Count); i++)
            {
                var slot = int.Parse(Value(flags![i], "Flags")!);
                var feeder = inputs[i].Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == "Operand") ?? inputs[i];
                var own = feeder.Elements("o").Any(e => (string?)e.Attribute("n") == "Flags") ? Flags(feeder) : 0;
                Assert.False((slot & bits) != 0 && (own & bits) != 0, $"pin {i + 1} of box {Value(box, "BoxType")} has a modifier in both encodings");
            }
        }
    }

    // ---- coils ----

    [Fact]
    public void Set_coil_kind_changes_set_to_reset_and_refuses_a_jump()
    {
        var result = Apply(Ld, Op("set_coil_kind") with { ElementId = "26L", Kind = "reset" });
        Assert.Contains("bOut2 R= bD;", View(result.Body));
        Assert.Equal(3, Flags(Element(result.Body, "26L")));
        Accepted(Ld, result);

        var negated = Apply(Ld, Op("set_coil_kind") with { ElementId = "21L", Kind = "negated" });
        Assert.Contains("bOut1 := NOT ((bB AND NOT bC));", View(negated.Body));
        Assert.Throws<ArgumentException>(() => Apply(Ld, Op("set_coil_kind") with { ElementId = "12L", Kind = "set" }));
    }

    [Fact]
    public void Append_coil_adds_a_target_to_the_assignment()
    {
        var result = Apply(Ld, Declared("PROGRAM P VAR bOut9 : BOOL; END_VAR"), Op("append_coil") with { Network = "2", Text = "bOut9", Kind = "set" });
        var view = View(result.Body);
        Assert.Contains("bOut1 := (bB AND NOT bC);", view);
        Assert.Contains("bOut9 S= (bB AND NOT bC);", view);
        Assert.Contains(result.Notes, n => n.Contains("bOut9"));
        Accepted(Ld, result);
        Assert.Throws<ArgumentException>(() => Apply(Ld, Op("append_coil") with { Network = "1", Text = "bOut9" }));
    }

    // ---- network texts ----

    [Fact]
    public void Network_title_comment_and_commented_out()
    {
        var titled = Apply(Ld, Op("set_network_title") with { Network = "2", Text = "Output one" }, Op("set_network_comment") with { Network = "2", Text = "line 1\nline 2" });
        Assert.Contains("// ---- Network 2: Output one", View(titled.Body));
        Assert.Contains("line 2", View(titled.Body));
        Accepted(Ld, titled);

        var cleared = Apply(titled.Body, Op("set_network_title") with { Network = "2", Text = "" });
        Assert.NotNull(GraphicalWriteGuard.Check(titled.Body, cleared.Body, cleared.Scope).Refusal);
        Accepted(titled.Body, cleared, allowRemoval: 1);

        var commented = Apply(Ld, Op("set_network_commented_out") with { Network = "2", CommentedOut = true });
        Assert.Contains("(commented out, does not run)", View(commented.Body));
        Assert.Contains("// bOut1 := (bB AND NOT bC);", View(commented.Body));
        Accepted(Ld, commented);
    }

    [Fact]
    public void A_label_that_a_jump_uses_is_renamed_only_with_its_jumps()
    {
        var error = Assert.Throws<ArgumentException>(() => Apply(Ld, Op("set_network_label") with { Network = "3", Text = "lblNew" }));
        Assert.Contains("jump", error.Message);
        Assert.Throws<ArgumentException>(() => Apply(Ld, Op("set_network_label") with { Network = "3", Text = "", UpdateJumps = true }));
        Assert.Throws<ArgumentException>(() => Apply(Ld, Op("set_network_label") with { Network = "2", Text = "lblSkip" }));

        var result = Apply(Ld, Op("set_network_label") with { Network = "3", Text = "lblNew", UpdateJumps = true });
        var view = View(result.Body);
        Assert.Contains("JMP lblNew;", view);
        Assert.Contains("[label lblNew]", view);
        Assert.DoesNotContain("lblSkip", view);
        Accepted(Ld, result);

        var free = Apply(Ld, Op("set_network_label") with { Network = "2", Text = "lblTwo" });
        Assert.Contains("[label lblTwo]", View(free.Body));
        Accepted(Ld, free);
    }

    // ---- whole networks ----

    [Fact]
    public void Move_network_reorders_without_a_removal()
    {
        var networks = NwlNetworks.List(Ld);
        var id = GraphicalBodyInfo.Of(Ld)!.Networks![1].Id;
        var result = Apply(Ld, Op("move_network") with { NetworkId = id, Position = 4 });
        var view = View(result.Body);
        Assert.True(view.IndexOf("bOut1 :=", StringComparison.Ordinal) > view.IndexOf("RETURN", StringComparison.Ordinal));
        Assert.Equal(networks.Count, NwlNetworks.List(result.Body).Count);
        Assert.Equal(4, NwlNetworks.FindById(result.Body, id!));
        var check = Accepted(Ld, result);
        Assert.Empty(check.Removals);
    }

    [Fact]
    public void Move_network_refuses_to_turn_a_forward_jump_into_a_backward_jump()
    {
        // FBD: n1 jumps to lblSkip in n3. Moving n3 in front of n1, or n1 behind n3, makes the jump go back.
        var info = GraphicalBodyInfo.Of(Fbd)!;
        var label = Assert.Throws<ArgumentException>(() => Apply(Fbd, Op("move_network") with { NetworkId = info.Networks![2].Id, Position = 1 }));
        Assert.Contains("backward", label.Message);
        Assert.Contains("lblSkip", label.Message);
        var jump = Assert.Throws<ArgumentException>(() => Apply(Ld, Op("move_network") with { NetworkId = GraphicalBodyInfo.Of(Ld)!.Networks![0].Id, Position = 4 }));
        Assert.Contains("backward", jump.Message);

        // A copy of the jump network behind the label would jump back too.
        Assert.Throws<ArgumentException>(() => Apply(Ld, Op("duplicate_network") with { Network = "1", Position = 5 }));

        // The label moving later keeps the jump forward.
        var forward = Apply(Ld, Op("move_network") with { NetworkId = GraphicalBodyInfo.Of(Ld)!.Networks![2].Id, Position = 4 });
        Accepted(Ld, forward);
    }

    [Fact]
    public void Duplicate_network_gives_fresh_ids_and_a_unique_label()
    {
        var info = GraphicalBodyInfo.Of(Fbd)!;
        var result = Apply(Fbd, Op("duplicate_network") with { NetworkId = info.Networks![2].Id });
        Assert.Equal(4, NwlNetworks.List(result.Body).Count);
        Assert.Contains("[label lblSkip_2]", View(result.Body));
        var ids = GraphicalXml.Parse(result.Body).Descendants("v").Where(v => (string?)v.Attribute("n") == "Id").Select(v => v.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Empty(NwlValidator.Validate(result.Body).Where(v => v.Action == GraphicalRuleAction.Enforce));
        var check = Accepted(Fbd, result);
        Assert.Empty(check.Repairs);

        var timer = Apply(Fbd, Op("duplicate_network") with { NetworkId = info.Networks[1].Id, Position = 1 });
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(View(timer.Body), @"fbT\(").Count);
        Accepted(Fbd, timer);
    }

    [Fact]
    public void Duplicate_network_gives_rung_conditions_new_var_ids()
    {
        var body = Complete(Nwl(Network(DemuxDefinition(1, Operand("bA")) + Assign("bOut1", DemuxReference(1)) + Assign("bOut2", DemuxReference(1)))));
        var result = Apply(body, Op("duplicate_network") with { Network = "1" });
        var root = GraphicalXml.Parse(result.Body);
        var varIds = root.Descendants("v").Where(v => (string?)v.Attribute("n") == "VarId").Select(v => v.Value).ToList();
        Assert.Equal(["1", "1", "1", "2", "2", "2"], varIds);
        Assert.Equal("2", root.Descendants("v").Single(v => (string?)v.Attribute("n") == "BranchCounter").Value);
        Assert.DoesNotContain(NwlValidator.Validate(result.Body), v => v.Rule == "demux");
        Accepted(body, result);
    }

    [Fact]
    public void Delete_network_is_refused_while_a_jump_uses_its_label()
    {
        var info = GraphicalBodyInfo.Of(Ld)!;
        var error = Assert.Throws<ArgumentException>(() => Apply(Ld, Op("delete_network") with { NetworkId = info.Networks![2].Id }));
        Assert.Contains("lblSkip", error.Message);

        var result = Apply(Ld, Op("delete_network") with { NetworkId = info.Networks[1].Id });
        Assert.Equal(3, NwlNetworks.List(result.Body).Count);
        Assert.DoesNotContain("bOut1", View(result.Body));
        var check = Accepted(Ld, result);
        Assert.Contains(check.Warnings, w => w.StartsWith("Removed as requested", StringComparison.Ordinal));
    }

    // ---- adding ----

    [Fact]
    public void Add_operator_input_keeps_input_flags_in_step()
    {
        var result = Apply(Ld, Declared("PROGRAM P VAR bE : BOOL; END_VAR"), Op("add_operator_input") with { ElementId = "20L", Text = "bE" });
        Assert.Contains("bOut1 := (bB AND NOT bC AND bE);", View(result.Body));
        var box = Element(result.Body, "20L");
        Assert.Equal(3, box.Elements("l2").Single(l => (string?)l.Attribute("n") == "InputFlags").Elements().Count());
        Assert.Equal(3, box.Elements("l2").Single(l => (string?)l.Attribute("n") == "InputItems").Elements().Count());
        Accepted(Ld, result);

        var first = Apply(Ld, Op("add_operator_input") with { ElementId = "20L", Text = "TRUE", Pin = 1 });
        Assert.Contains("bOut1 := (TRUE AND bB AND NOT bC);", View(first.Body));
        Accepted(Ld, first);
        Assert.Throws<ArgumentException>(() => Apply(Fbd, Op("add_operator_input") with { ElementId = "9L", Text = "bX" }));
    }

    [Fact]
    public void Add_operator_input_never_takes_the_place_of_the_MUX_selector()
    {
        var body = Complete(Nwl(Network(Assign("nOut", Box("MUX", Operand("nK") + Operand("n0") + Operand("n1"), callType: "Mux", id: "6L")))));
        var muxId = NwlEditor.ListElements(body).Single(e => e.Kind == "box" && e.Name == "MUX").Id;
        var error = Assert.Throws<ArgumentException>(() => Apply(body, Op("add_operator_input") with { ElementId = muxId, Text = "n9", Pin = 1, Type = "INT" }));
        Assert.Contains("selector", error.Message);

        var added = Apply(body, Op("add_operator_input") with { ElementId = muxId, Text = "n9", Type = "INT" });
        Assert.Contains("MUX(nK, n0, n1, n9)", View(added.Body));
    }

    private const string ProgramDeclaration = "PROGRAM P\nVAR\n  fbT2 : TON; // timer\n  fbC : FB_Count;\n  fbL : FB_Lib;\n  bQ : BOOL;\n  tEt : TIME;\nEND_VAR";

    private static string? Declarations(string name) => name switch
    {
        "FB_Count" => "FUNCTION_BLOCK FB_Count\nVAR_INPUT\n  bUp : BOOL;\n  nMax : INT := 10;\nEND_VAR\nVAR_OUTPUT\n  bFull : BOOL;\n  nCount : INT;\nEND_VAR",
        "FB_Count2" => "FUNCTION_BLOCK FB_Count2 EXTENDS FB_Count\nVAR_INPUT\n  bReset : BOOL;\nEND_VAR",
        _ => null,
    };

    [Fact]
    public void Add_fb_call_builds_the_box_from_the_declaration()
    {
        var symbols = Declared(ProgramDeclaration, Declarations);
        var result = Apply(Fbd, symbols, Op("add_fb_call") with
        {
            BoxType = "TON", Instance = "fbT2", Title = "Delay",
            Inputs = new() { ["IN"] = "bA", ["PT"] = "T#5S" },
            Outputs = new() { ["Q"] = "bQ", ["ET"] = "tEt" },
        });
        var view = View(result.Body);
        Assert.Contains("// ---- Network 4: Delay", view);
        Assert.Contains("fbT2(IN := bA, PT := T#5S);", view);
        Assert.Contains("bQ := fbT2.Q;", view);
        Assert.Contains("tEt := fbT2.ET;", view);
        Assert.Equal(new GraphicalEditScope("insert", 4), result.Scope);
        var check = Accepted(Fbd, result);
        Assert.Empty(check.Repairs);
        Assert.Empty(result.Unchecked);

        var project = Apply(Fbd, symbols, Op("add_fb_call") with { BoxType = "FB_Count", Instance = "fbC", Position = 1, Inputs = new() { ["bUp"] = "bA" } });
        Assert.Contains("fbC(bUp := bA);", View(project.Body));
        Accepted(Fbd, project);
    }

    [Fact]
    public void Add_fb_call_refuses_an_undeclared_instance_and_unknown_pins()
    {
        var symbols = Declared(ProgramDeclaration, Declarations);
        Assert.Contains("not declared", Assert.Throws<ArgumentException>(() => Apply(Fbd, symbols, Op("add_fb_call") with { BoxType = "TON", Instance = "fbNone" })).Message);
        Assert.Contains("declared as", Assert.Throws<ArgumentException>(() => Apply(Fbd, symbols, Op("add_fb_call") with { BoxType = "TOF", Instance = "fbT2" })).Message);
        Assert.Throws<ArgumentException>(() => Apply(Fbd, symbols, Op("add_fb_call") with { BoxType = "TON", Instance = "fbT2", Inputs = new() { ["XX"] = "bA" } }));
        Assert.Contains("not known", Assert.Throws<ArgumentException>(() => Apply(Fbd, symbols, Op("add_fb_call") with { BoxType = "FB_Lib", Instance = "fbL" })).Message);

        var library = Apply(Fbd, symbols, Op("add_fb_call") with
        {
            BoxType = "FB_Lib", Instance = "fbL", InputPins = ["bStart:BOOL", "nMode:INT"], OutputPins = ["bDone:BOOL"], Inputs = new() { ["bStart"] = "bA" },
        });
        Assert.Single(library.Unchecked);
        Assert.Contains("fbL(bStart := bA);", View(library.Body));
        Accepted(Fbd, library);
    }

    [Fact]
    public void Change_fb_type_rebuilds_the_box_and_a_raw_box_type_change_is_refused()
    {
        var symbols = Declared(ProgramDeclaration.Replace("fbC : FB_Count", "fbC : FB_Count2"), Declarations);
        var added = Apply(Fbd, Declared(ProgramDeclaration, Declarations),
            Op("add_fb_call") with { BoxType = "FB_Count", Instance = "fbC", Inputs = new() { ["bUp"] = "bA", ["nMax"] = "5" }, Outputs = new() { ["nCount"] = "nC" } });
        var boxId = NwlEditor.ListElements(added.Body).Single(e => e.Kind == "box" && e.Name == "FB_Count fbC").Id;

        var changed = Apply(added.Body, symbols, Op("change_fb_type") with { ElementId = boxId, BoxType = "FB_Count2", Inputs = new() { ["bReset"] = "bB" } });
        var view = View(changed.Body);
        Assert.Contains("fbC(bUp := bA, nMax := 5, bReset := bB);  // FB_Count2", view);
        Assert.Contains("nC := fbC.nCount;", view);
        var box = NwlEditor.ListElements(changed.Body).Single(e => e.Kind == "box" && e.Name.StartsWith("FB_Count2", StringComparison.Ordinal));
        Assert.NotEqual(boxId, box.Id);
        Assert.Contains("\"FB_Count2\"", GraphicalXml.Serialize(GraphicalXml.Parse(changed.Body)));
        Accepted(added.Body, changed);

        // The same type change written as XML on the same box is refused.
        var raw = added.Body.Replace("<v n=\"BoxType\">\"FB_Count\"</v>", "<v n=\"BoxType\">\"FB_Count2\"</v>");
        var refusal = GraphicalWriteGuard.Check(added.Body, raw).Refusal;
        Assert.NotNull(refusal);
        Assert.Contains("change_fb_type", refusal);
    }

    [Fact]
    public void Change_fb_type_keeps_the_modifiers_of_kept_inputs_and_outputs()
    {
        var symbols = Declared(ProgramDeclaration.Replace("fbC : FB_Count", "fbC : FB_Count2"), Declarations);
        var added = Apply(Fbd, Declared(ProgramDeclaration, Declarations),
            Op("add_fb_call") with { BoxType = "FB_Count", Instance = "fbC", Inputs = new() { ["bUp"] = "bA", ["nMax"] = "5" }, Outputs = new() { ["nCount"] = "nC" } });
        var elements = NwlEditor.ListElements(added.Body);
        var boxId = elements.Single(e => e.Kind == "box" && e.Name == "FB_Count fbC").Id;
        var outputId = elements.Single(e => e.Name == "nC").Id;
        var modified = Apply(added.Body,
            Op("set_pin_modifier") with { ElementId = boxId, PinName = "bUp", Modifier = "rising" },
            Op("set_coil_kind") with { ElementId = outputId, Kind = "negated" });
        Assert.Contains("NOT (fbC.nCount)", View(modified.Body));

        var changed = Apply(modified.Body, symbols, Op("change_fb_type") with { ElementId = boxId, BoxType = "FB_Count2" });
        var view = View(changed.Body);
        Assert.Contains("NOT (fbC.nCount)", view);
        Assert.Contains("R_EDGE(bA)", view);
        var check = Accepted(modified.Body, changed);
        Assert.Equal(0, check.RemovalCount);

        // A modifier in the box's InputFlags entry stays too, with one entry per input of the new type.
        var root = GraphicalXml.Parse(added.Body);
        var box = root.Descendants("o").Single(o => Value(o, "BoxType") == "\"FB_Count\"");
        var nullFlags = box.Elements().Single(e => (string?)e.Attribute("n") == "InputFlags");
        nullFlags.ReplaceWith(new XElement("l2", new XAttribute("n", "InputFlags"), new XAttribute("cet", "Flags"),
            new XElement("o", new XElement("v", new XAttribute("n", "Flags"), "1"), new XElement("v", new XAttribute("n", "Fixed"), "false"), new XElement("v", new XAttribute("n", "Extensible"), "false")),
            new XElement("o", new XElement("v", new XAttribute("n", "Flags"), "0"), new XElement("v", new XAttribute("n", "Fixed"), "false"), new XElement("v", new XAttribute("n", "Extensible"), "false"))));
        var flagged = GraphicalXml.Serialize(root);
        Assert.Contains("NOT (bA)", View(flagged));
        var rebuilt = Apply(flagged, symbols, Op("change_fb_type") with { ElementId = boxId, BoxType = "FB_Count2" });
        Assert.Contains("NOT (bA)", View(rebuilt.Body));
        var newBox = GraphicalXml.Parse(rebuilt.Body).Descendants("o").Single(o => Value(o, "BoxType") == "\"FB_Count2\"");
        Assert.Equal(3, newBox.Elements("l2").Single(l => (string?)l.Attribute("n") == "InputFlags").Elements().Count());
        Assert.Equal(0, Accepted(flagged, rebuilt).RemovalCount);
    }

    // ---- several operations and the write checks ----

    [Fact]
    public void Several_operations_run_in_order_and_name_networks_by_id()
    {
        var info = GraphicalBodyInfo.Of(Ld)!;
        var result = Apply(Ld,
            Op("duplicate_network") with { NetworkId = info.Networks![1].Id },
            Op("set_network_title") with { NetworkId = info.Networks[1].Id, Text = "Original" },
            Op("set_coil_kind") with { ElementId = "21L", Kind = "set" });
        Assert.Null(result.Scope);
        var view = View(result.Body);
        Assert.Contains("Network 2: Original", view);
        Assert.Contains("bOut1 S= (bB AND NOT bC);", view);
        Assert.Contains("bOut1 := (bB AND NOT bC);", view);
        Accepted(Ld, result);
    }

    [Fact]
    public void Normalize_checks_the_arguments()
    {
        Assert.Throws<ArgumentException>(() => NwlEditor.Normalize([]));
        Assert.Throws<ArgumentException>(() => NwlEditor.Normalize([Op("explode")]));
        Assert.Throws<ArgumentException>(() => NwlEditor.Normalize([Op("set_pin_modifier") with { ElementId = "1", Pin = 1, Modifier = "twice" }]));
        Assert.Throws<ArgumentException>(() => NwlEditor.Normalize([Op("move_network") with { Network = "1" }]));
        Assert.Throws<ArgumentException>(() => NwlEditor.Normalize([Op("delete_network") with { ExpectedNetworkHash = "abc", Network = "1" }]));
        Assert.Equal("rename_operand", NwlEditor.Normalize([Op(" Rename_Operand ") with { OldName = "a", NewName = "b" }])[0].Operation);
    }

    // ---- network insert of a foreign fragment ----

    [Fact]
    public void A_foreign_network_insert_gets_unique_ids_fresh_var_ids_and_a_complete_type_list()
    {
        // The target uses no box and no rung condition, so its TypeList lacks those types.
        var target = Complete(Nwl(Network(Assign("bOut", Operand("bIn"))), Network(DemuxDefinition(1, Operand("bA")) + Assign("bX", DemuxReference(1)))));
        // A network from another body: a box (TON from the FBD fixture) with Ids that collide, and a rung condition with VarId 1.
        var fbdNetwork = NwlNetworks.Get(Fbd, "2");
        var demuxNetwork = NwlNetworks.Get(Complete(Nwl(Network(DemuxDefinition(1, Operand("bC")) + Assign("bY", DemuxReference(1))))), "1");

        var withBox = NwlNetworks.Insert(target, 0, fbdNetwork);
        var boxCheck = GraphicalWriteGuard.Check(target, withBox, new GraphicalEditScope("insert", 3));
        Assert.True(boxCheck.Refusal is null, boxCheck.Refusal);
        var withBoth = NwlNetworks.Insert(boxCheck.Body, 0, demuxNetwork);
        var check = GraphicalWriteGuard.Check(boxCheck.Body, withBoth, new GraphicalEditScope("insert", 4));
        Assert.True(check.Refusal is null, check.Refusal);

        var root = GraphicalXml.Parse(check.Body);
        var ids = root.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id" && v.Parent!.Elements().Any(e => (string?)e.Attribute("n") == "NetworkItems") == false)
            .Select(v => v.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        var definitions = root.Descendants("o").Where(o => o.Elements().Any(e => (string?)e.Attribute("n") == "VarId") && o.Elements("o").Any(e => (string?)e.Attribute("n") == "Input"))
            .Select(o => Value(o, "VarId")).ToList();
        Assert.Equal(definitions.Count, definitions.Distinct().Count());
        var listed = root.Element("XmlArchive")!.Element("TypeList")!.Elements("Type").Select(t => (string)t.Attribute("n")!).ToHashSet();
        Assert.Contains("BoxTreeBox", listed);
        Assert.Contains("ParamList", listed);
        Assert.Empty(NwlValidator.Validate(check.Body).Where(v => v.Action == GraphicalRuleAction.Enforce));
    }

    // ---- symbol context ----

    [Fact]
    public void Symbol_context_tells_types_of_paths_and_literals()
    {
        var symbols = new PlcSymbolContext(["PROGRAM P\nVAR\n  fbC : FB_Count2;\n  arr : ARRAY[0..3] OF FB_Count;\n  t : TON;\n  (* bHidden : INT; *)\nEND_VAR"], Declarations,
            () => [("GVL_Io", "VAR_GLOBAL\n  bLamp AT %Q* : BOOL;\n  rSpeed : REAL := 1.5;\nEND_VAR")]);
        Assert.Equal("BOOL", symbols.TypeOf("fbC.bFull"));
        Assert.Equal("BOOL", symbols.TypeOf("fbC.bReset"));
        Assert.Equal("INT", symbols.TypeOf("arr[2].nCount"));
        Assert.Equal("TIME", symbols.TypeOf("t.ET"));
        Assert.Equal("BOOL", symbols.TypeOf("GVL_Io.bLamp"));
        Assert.Equal("REAL", symbols.TypeOf("rSpeed"));
        Assert.Equal("BOOL", symbols.TypeOf("TRUE"));
        Assert.Equal("TIME", symbols.TypeOf("T#1S"));
        Assert.Equal("INT", symbols.TypeOf("3000"));
        Assert.Null(symbols.TypeOf("bHidden"));
        Assert.Null(symbols.TypeOf("fbC.nothing"));
        var pins = symbols.FunctionBlock("FB_Count2")!;
        Assert.Equal(["bUp", "nMax", "bReset"], pins.Inputs.Select(p => p.Name));
        Assert.Equal(["bFull", "nCount"], pins.Outputs.Select(p => p.Name));
        Assert.Equal(["IN", "PT"], symbols.FunctionBlock("Tc2_Standard.TON")!.Inputs.Select(p => p.Name));
    }
}
