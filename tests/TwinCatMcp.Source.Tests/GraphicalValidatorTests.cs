using System.Xml.Linq;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>Edits made on the parsed body of a complete fixture.</summary>
internal static class BodyEdit
{
    public static string Apply(string body, Action<XElement> edit)
    {
        var root = GraphicalXml.Parse(body);
        edit(root);
        return GraphicalXml.Serialize(root);
    }

    public static XElement Field(XElement o, string name) => o.Elements().First(e => (string?)e.Attribute("n") == name);

    public static IEnumerable<XElement> Objects(XElement root, string type)
        => root.Descendants("o").Where(o => ((string?)o.Attribute("t") ?? (string?)o.Parent?.Attribute("cet")) == type);

    public static XElement Box(XElement root, string boxType)
        => Objects(root, "BoxTreeBox").First(b => Field(b, "BoxType").Value == $"\"{boxType}\"");

    public static XElement Operand(XElement root, string name)
        => root.Descendants("o").First(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Operand" && v.Value == $"\"{name}\""));

    public static List<XElement> Networks(XElement root)
        => root.Descendants("l2").First(l => (string?)l.Attribute("n") == "NetworkList").Elements("o").ToList();

    public static XElement List(XElement o, string name) => o.Elements("l2").First(e => (string?)e.Attribute("n") == name);
}

public sealed class NwlValidatorTests
{
    /// <summary>Three networks: an AND into a coil, a TON call, a shared rung condition used by an OR.</summary>
    internal static string Base() => Complete(Nwl(
        Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"), inputFlags: [0, 1])), "Interlock"),
        Network(Assign("bQ2", Box("TON", Operand("bStart") + Operand("tDelay"), inputFlags: [0, 0], inputNames: ["IN", "PT"], instance: "fbTimer1",
            callType: "FunctionBlock")), "Delay"),
        Network(DemuxDefinition(1, Operand("bC")) + Assign("bQ3", Box("OR", DemuxReference(1) + Operand("bD"), callType: "Or")), "Shared")));

    private static string Edit(string body, Action<XElement> edit) => BodyEdit.Apply(body, edit);

    [Fact]
    public void A_complete_fixture_breaks_no_rule()
    {
        var body = Base();
        Assert.Empty(NwlValidator.Validate(body));
        Assert.Contains("<Type n=\"BoxTreeDemux\">", body);
        Assert.Contains("<v n=\"BranchCounter\">1</v>", body);
        var check = GraphicalWriteGuard.Check(body, body);
        Assert.Null(check.Refusal);
        Assert.Empty(check.Warnings);
        Assert.Empty(check.Repairs);
        Assert.Same(body, check.Body);
    }

    public static TheoryData<string, string, Action<XElement>> EnforcedMutations() => new()
    {
        { "structure", "structure", r => r.Element("XmlArchive")!.Element("TypeList")!.Remove() },
        { "type", "type", r => BodyEdit.Field(BodyEdit.Box(r, "TON"), "Instance").Attribute("t")!.Remove() },
        { "missing field", "fields", r => BodyEdit.Field(BodyEdit.Operand(r, "bA"), "SymbolComment").Remove() },
        { "extra field", "fields", r => BodyEdit.Operand(r, "bA").Add(new XElement("v", new XAttribute("n", "Bogus"), "1")) },
        { "slot", "slot", r => BodyEdit.Field(BodyEdit.Box(r, "TON"), "Instance").SetAttributeValue("t", "Flags") },
        { "untyped list item", "list-typing", r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputItems").Attribute("cet")!.Remove() },
        { "lexical", "lexical", r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "EN").Value = "no" },
        { "type the catalog lacks", "typelist", r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "CallType").SetAttributeValue("t", "Operator2") },
        { "demux reference without definition", "demux", r => BodyEdit.Field(BodyEdit.Objects(r, "BoxTreeDemux").Last(), "VarId").Value = "5" },
        { "demux definition nested", "demux", r =>
            {
                var definition = BodyEdit.Objects(r, "BoxTreeDemux").First();
                var or = BodyEdit.Box(r, "OR");
                definition.Remove();
                BodyEdit.List(or, "InputItems").Add(definition);
                BodyEdit.Field(definition, "VarId").Value = "1";
            } },
        { "null input", "input-null", r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputItems").Elements().Last().ReplaceWith(new XElement("n")) },
        { "two null outputs", "output-null", r => BodyEdit.List(BodyEdit.Field(BodyEdit.Box(r, "AND"), "OutputItems"), "OutputItems").Add(new XElement("n")) },
        { "names and types", "paramlist", r => BodyEdit.List(BodyEdit.Field(BodyEdit.Box(r, "TON"), "InputParam"), "Names").Add(new XElement("v", "ET")) },
        { "output names", "output-names", r =>
            {
                var param = BodyEdit.Field(BodyEdit.Box(r, "TON"), "OutputParam");
                BodyEdit.List(param, "Names").Add(new XElement("v", "ET"));
                BodyEdit.List(param, "Types").Add(new XElement("v", "TIME"));
            } },
        { "EN without EN name", "en", r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "EN").Value = "true" },
        { "function block without instance", "fb-instance", r => BodyEdit.Field(BodyEdit.Field(BodyEdit.Box(r, "TON"), "Instance"), "IsInstance").Value = "false" },
        { "snippet flag", "st-snippet", r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "ProvidesSTSnippet").Value = "true" },
        { "InputFlags shorter than inputs", "input-flags", r => BodyEdit.List(BodyEdit.Box(r, "TON"), "InputFlags").Elements().Last().Remove() },
        { "double negation", "double-negation", r => BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "bB"), "Flags"), "Flags").Value = "1" },
    };

    [Theory]
    [MemberData(nameof(EnforcedMutations))]
    public void Each_enforced_rule_refuses_the_edit_that_breaks_it(string name, string rule, Action<XElement> mutate)
    {
        var body = Base();
        var mutated = Edit(body, mutate);
        Assert.Contains(NwlValidator.Validate(mutated), v => v.Rule == rule);

        var result = NwlValidator.Check(body, mutated);
        Assert.True(result.Refused.Any(v => v.Rule == rule), $"{name}: not refused. Refused: {string.Join(" | ", result.Refused)}");
        Assert.NotNull(GraphicalWriteGuard.Check(body, mutated).Refusal);
    }

    public static TheoryData<string, string, Action<XElement>> RepairedMutations() => new()
    {
        { "Id used in another network", "duplicate-id", r => BodyEdit.Field(BodyEdit.Operand(r, "bD").Parent!, "Id").Value = BodyEdit.Field(BodyEdit.Operand(r, "bA").Parent!, "Id").Value },
        { "network Id used twice", "duplicate-id", r => BodyEdit.Field(BodyEdit.Networks(r)[2], "Id").Value = BodyEdit.Field(BodyEdit.Networks(r)[0], "Id").Value },
        { "VarId defined in two networks", "demux", r =>
            {
                // A copy of network 3's definition in front of network 2 (its Ids collide as well).
                var definition = new XElement(BodyEdit.Objects(r, "BoxTreeDemux").First());
                BodyEdit.List(BodyEdit.Networks(r)[1], "NetworkItems").AddFirst(definition);
            } },
        { "item with its own t in a typed list", "list-typing", r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputItems").Elements().First().SetAttributeValue("t", "BoxTreeOperand") },
        { "type missing from the TypeList", "typelist", r => r.Descendants("Type").First(t => (string?)t.Attribute("n") == "BoxTreeDemux").Remove() },
        { "wrong GUID", "typelist", r => r.Descendants("Type").First(t => (string?)t.Attribute("n") == "BoxTreeBox").Value = "{00000000-0000-0000-0000-000000000000}" },
    };

    [Theory]
    [MemberData(nameof(RepairedMutations))]
    public void Rules_the_server_can_repair_are_caught_and_repaired(string name, string rule, Action<XElement> mutate)
    {
        var body = Base();
        var mutated = Edit(body, mutate);
        Assert.Contains(NwlValidator.Validate(mutated), v => v.Rule == rule);

        var result = NwlValidator.Check(body, mutated);
        Assert.True(result.Refused.Count == 0, $"{name}: {string.Join(" | ", result.Refused)}");
        Assert.NotEmpty(result.Repairs);
        Assert.DoesNotContain(NwlValidator.Validate(result.Body), v => v.Rule == rule);
    }

    [Fact]
    public void Warn_rules_are_reported_and_never_refused()
    {
        var body = Base();
        var mutated = Edit(body, r =>
        {
            BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "bQ1"), "Flags"), "Flags").Value = "128";                // unknown flag bit
            BodyEdit.Field(BodyEdit.Field(BodyEdit.Box(r, "TON"), "Instance"), "Type").ReplaceWith(XElement.Parse("<v n=\"Type\">\"TOF\"</v>"));
            BodyEdit.Field(BodyEdit.Box(r, "OR"), "BoxType").Value = "\"XOR\"";                                           // CallType Or with XOR
            BodyEdit.Field(BodyEdit.Objects(r, "NWLImplementationObject").First(), "BranchCounter").Value = "0";
        });
        var check = GraphicalWriteGuard.Check(body, mutated);
        Assert.Null(check.Refusal);
        // The edit lowered BranchCounter below the VarIds, so it is raised again.
        Assert.Contains(check.Repairs, r => r.StartsWith("BranchCounter raised from 0 to 1", StringComparison.Ordinal));
        var text = string.Join("\n", check.Warnings);
        Assert.Contains("Flags 128", text);
        Assert.Contains("TOF", text);
        Assert.Contains("CallType Or goes with box type OR", text);
        Assert.DoesNotContain("negated twice", text);
    }

    [Fact]
    public void Negation_in_both_encodings_with_an_edge_is_a_warning()
    {
        var mutated = Edit(Base(), r =>
        {
            BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "bB"), "Flags"), "Flags").Value = "17";
        });
        var violation = Assert.Single(NwlValidator.Validate(mutated));
        Assert.Equal("negation-both", violation.Rule);
        Assert.Equal(GraphicalRuleAction.Warn, violation.Action);
    }

    // ---- differential -------------------------------------------------------------------------------------

    /// <summary>A body whose AND box TwinCAT stored with an InputFlags list too short (a legacy fault).</summary>
    private static string WithShortFlags() => Edit(Base(), r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputFlags").Elements().Last().Remove());

    [Fact]
    public void A_fault_the_stored_body_has_does_not_block_an_unrelated_edit()
    {
        var stored = WithShortFlags();
        var edited = Edit(stored, r => BodyEdit.Field(BodyEdit.Networks(r)[1], "Title").Value = "\"Delay changed\"");
        var result = NwlValidator.Check(stored, edited);
        Assert.Empty(result.Refused);
        Assert.Equal("input-flags", Assert.Single(result.Existing).Rule);
        Assert.Contains("Already in the stored body", Assert.Single(GraphicalWriteGuard.Check(stored, edited).Warnings));
    }

    [Fact]
    public void A_fault_in_the_edited_network_stays_existing_while_the_faulty_box_moves()
    {
        var stored = WithShortFlags();
        // A new coil in front of the AND network's assignment moves the box's path; its content is the same.
        var coil = XElement.Parse(NwlNetworks.Get(Complete(Nwl(Network(Assign("bQ9", Operand("bZ"))))), "1"));
        var edited = Edit(stored, r => BodyEdit.List(BodyEdit.Networks(r)[0], "NetworkItems").AddFirst(BodyEdit.List(coil, "NetworkItems").Elements().First()));
        var result = NwlValidator.Check(stored, edited);
        Assert.DoesNotContain(result.Refused, v => v.Rule == "input-flags");
        Assert.Contains(result.Existing, v => v.Rule == "input-flags");
    }

    [Fact]
    public void A_second_violation_on_an_element_that_already_has_one_is_refused()
    {
        var stored = WithShortFlags();
        var edited = Edit(stored, r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "EN").Value = "maybe");
        var result = NwlValidator.Check(stored, edited);
        Assert.Equal("lexical", Assert.Single(result.Refused).Rule);
        Assert.Contains(result.Existing, v => v.Rule == "input-flags");

        // A second fault of the same rule on the same box: one more missing field.
        var oneMissing = Edit(stored, r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "ENO").Remove());
        var twoMissing = Edit(oneMissing, r => BodyEdit.Field(BodyEdit.Box(r, "AND"), "ContainsExtensibleInputs").Remove());
        Assert.Contains(NwlValidator.Check(oneMissing, twoMissing).Refused, v => v.Rule == "fields");
        Assert.Empty(NwlValidator.Check(oneMissing, oneMissing).Refused);
    }

    [Fact]
    public void A_copy_of_a_faulty_network_is_refused_although_the_original_is_tolerated()
    {
        var stored = WithShortFlags();
        var copy = NwlNetworks.Get(stored, "1");
        var inserted = NwlNetworks.Insert(stored, 0, copy);
        var byScope = NwlValidator.Check(stored, inserted, new GraphicalEditScope("insert", 4));
        Assert.Contains(byScope.Refused, v => v.Rule == "input-flags");
        Assert.Contains(byScope.Existing, v => v.Rule == "input-flags");

        // A whole-body write: the networks are matched by content, with the same answer.
        var whole = NwlValidator.Check(stored, inserted);
        Assert.Single(whole.Refused, v => v.Rule == "input-flags");
    }

    [Fact]
    public void A_fault_stays_existing_when_networks_are_inserted_in_front()
    {
        var stored = WithShortFlags();
        var inserted = NwlNetworks.Insert(stored, 1, NwlNetworks.Get(Base(), "2"));
        foreach (var result in new[] { NwlValidator.Check(stored, inserted, new GraphicalEditScope("insert", 1)), NwlValidator.Check(stored, inserted) })
        {
            Assert.Empty(result.Refused);
            Assert.Contains(result.Existing, v => v.Rule == "input-flags" && v.Where.StartsWith("network 2", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Editing_the_faulty_box_so_the_fault_changes_counts_as_introduced()
    {
        var stored = Edit(Base(), r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputFlags").RemoveNodes());   // 0 flags for 2 inputs
        var worse = Edit(stored, r => BodyEdit.List(BodyEdit.Box(r, "AND"), "InputItems").Add(XElement.Parse(Operand("bX").Replace("<o t=\"BoxTreeOperand\">", "<o>"))));
        Assert.Contains(NwlValidator.Check(stored, worse).Refused, v => v.Rule == "input-flags");
    }

    // ---- InputFlags: at least as many entries as inputs -----------------------------------------------------

    [Fact]
    public void InputFlags_longer_than_the_inputs_is_valid_and_input_names_are_no_rule()
    {
        // Seven flags for six inputs, as TwinCAT itself stored one box.
        var six = string.Concat(Enumerable.Range(1, 6).Select(i => Operand($"b{i}")));
        var body = Complete(Nwl(Network(Assign("bQ", Box("AND", six, inputFlags: [0, 0, 1, 0, 0, 0, 0])))));
        Assert.Empty(NwlValidator.Validate(body));

        // A function block whose names do not match its inputs: no rule (EN-only names, empty operator lists occur).
        var names = Complete(Nwl(Network(Assign("bQ", Box("TON", Operand("bA"), inputNames: ["IN", "PT", "X"], instance: "fbTimer1", callType: "FunctionBlock")))));
        Assert.DoesNotContain(NwlValidator.Validate(names), v => v.Rule is "input-flags");
        Assert.Contains("PT", names);
    }

    [Fact]
    public void An_empty_flag_list_is_reported_by_the_check_and_by_the_view_alike()
    {
        var emptyList = Complete(Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b"), inputFlags: [])))));
        Assert.Equal("input-flags", Assert.Single(NwlValidator.Validate(emptyList)).Rule);
        Assert.Contains("WARNING", GraphicalCodeRenderer.Render(emptyList));

        var none = Complete(Nwl(Network(Assign("bQ", Box("AND", Operand("a") + Operand("b"))))));
        Assert.Empty(NwlValidator.Validate(none));
        Assert.DoesNotContain("WARNING", GraphicalCodeRenderer.Render(none));
    }

    /// <summary>
    /// XAE stores a short InputFlags list, but the POU then drops out of the compile and the export
    /// (docs/GRAPHICAL_PROBES.md, section 2), so the old override no longer writes it.
    /// </summary>
    [Fact]
    public void A_short_InputFlags_list_is_refused_even_with_the_old_override()
    {
        var body = Base();
        var mutated = Edit(body, r => BodyEdit.List(BodyEdit.Box(r, "TON"), "InputFlags").Elements().Last().Remove());
        Assert.Contains("drop out of the compile", GraphicalWriteGuard.Check(body, mutated).Refusal);
        var overridden = GraphicalWriteGuard.Check(body, mutated, allowInputFlagMismatch: true);
        Assert.NotNull(overridden.Refusal);
        Assert.Contains("allowInputFlagMismatch no longer writes it", overridden.Refusal);
    }

    [Fact]
    public void An_output_operand_with_LValue_false_is_a_note_only()
    {
        var body = Base();
        var mutated = Edit(body, r => BodyEdit.Field(BodyEdit.Operand(r, "bQ1"), "LValue").Value = "false");
        var check = NwlValidator.Check(body, mutated);
        Assert.Empty(check.Refused);
        Assert.Single(check.Warnings, v => v.Rule == "lvalue");
        Assert.DoesNotContain(NwlValidator.Check(mutated, mutated).Existing, v => v.Rule == "lvalue");
    }

    // ---- legacy bodies --------------------------------------------------------------------------------------

    public static TheoryData<string, Action<XElement>> LegacyFaults() => new()
    {
        { "Id -1L on two items", r =>
            {
                BodyEdit.Field(BodyEdit.Operand(r, "bA").Parent!, "Id").Value = "-1L";
                BodyEdit.Field(BodyEdit.Operand(r, "bB").Parent!, "Id").Value = "-1L";
            } },
        { "sentinel Id twice", r =>
            {
                BodyEdit.Field(BodyEdit.Operand(r, "bA"), "Id").Value = "2147483646L";
                BodyEdit.Field(BodyEdit.Operand(r, "bB"), "Id").Value = "2147483646L";
            } },
        { "duplicate label", r =>
            {
                BodyEdit.Field(BodyEdit.Networks(r)[0], "Label").Value = "\"L_SAME\"";
                BodyEdit.Field(BodyEdit.Networks(r)[1], "Label").Value = "\"L_SAME\"";
            } },
        { "seven flags for six inputs", r =>
            {
                var and = BodyEdit.Box(r, "AND");
                var flags = BodyEdit.List(and, "InputFlags");
                flags.Add(new XElement(flags.Elements().Last()));
            } },
        { "duplicate element Id", r => BodyEdit.Field(BodyEdit.Operand(r, "bB").Parent!, "Id").Value = BodyEdit.Field(BodyEdit.Operand(r, "bA").Parent!, "Id").Value },
        { "BranchCounter below the VarIds", r => BodyEdit.Field(BodyEdit.Objects(r, "NWLImplementationObject").First(), "BranchCounter").Value = "0" },
    };

    [Theory]
    [MemberData(nameof(LegacyFaults))]
    public void A_legacy_fault_does_not_block_an_unrelated_edit(string name, Action<XElement> fault)
    {
        var stored = Edit(Base(), fault);
        var edited = Edit(stored, r => BodyEdit.Field(BodyEdit.Operand(r, "bD"), "Operand").Value = "\"bD2\"");
        var check = GraphicalWriteGuard.Check(stored, edited);
        Assert.True(check.Refusal is null, $"{name}: {check.Refusal}");
        Assert.Equal(0, check.RemovalCount);
        Assert.Empty(check.Repairs);
    }

    // ---- repairs of inserted fragments ----------------------------------------------------------------------

    [Fact]
    public void A_foreign_fragment_gets_unique_Ids_fresh_VarIds_a_complete_TypeList_and_valid_list_typing()
    {
        // The target has no demux at all; the fragment is the shared-condition network of another body, whose
        // Ids and VarId collide, and whose lists carry a t on every item.
        var target = Complete(Nwl(
            Network(Assign("bQ1", Box("AND", Operand("bA") + Operand("bB"))), "One"),
            Network(DemuxDefinition(1, Operand("bC")) + Assign("bQ3", Box("OR", DemuxReference(1) + Operand("bD"), callType: "Or")), "Two")));
        var foreign = Base();
        var fragment = BodyEdit.Apply(NwlNetworks.Get(foreign, "3"), n =>
        {
            foreach (var list in n.DescendantsAndSelf("l2").Where(l => l.Attribute("cet") is not null && l.Elements("o").Any()).ToList())
            {
                foreach (var item in list.Elements("o"))
                    item.SetAttributeValue("t", (string)list.Attribute("cet")!);
                list.Attribute("cet")!.Remove();
            }
        });
        var inserted = NwlNetworks.Insert(target, 0, fragment);
        var before = NwlValidator.Validate(inserted);
        Assert.Contains(before, v => v.Rule == "duplicate-id");
        Assert.Contains(before, v => v.Rule == "demux");

        var result = NwlValidator.Check(target, inserted, new GraphicalEditScope("insert", 3));
        Assert.Empty(result.Refused);
        Assert.Empty(NwlValidator.Validate(result.Body));
        var repairs = string.Join("\n", result.Repairs);
        Assert.Contains("network 3: list typing", repairs);
        Assert.Contains("network 3:", repairs);
        Assert.Contains("Id(s) already used", repairs);
        Assert.Contains("demux VarId", repairs);
        Assert.Contains("BranchCounter raised from 1 to 2", repairs);

        // Networks 1 and 2 are untouched, character for character.
        Assert.Equal(NwlNetworks.Get(target, "1"), NwlNetworks.Get(result.Body, "1"));
        Assert.Equal(NwlNetworks.Get(target, "2"), NwlNetworks.Get(result.Body, "2"));
    }

    [Fact]
    public void A_type_a_new_network_brings_in_is_added_to_the_TypeList_and_an_unused_one_removed()
    {
        var target = Complete(Nwl(Network(Assign("bQ1", Operand("bA")), "One")));
        Assert.DoesNotContain("BoxTreeBox", target);
        var withBox = NwlNetworks.Insert(target, 0, NwlNetworks.Get(Base(), "1"));
        var added = NwlValidator.Check(target, withBox, new GraphicalEditScope("insert", 2));
        Assert.Contains(added.Repairs, r => r.Contains("added type 'BoxTreeBox'", StringComparison.Ordinal));
        Assert.Empty(NwlValidator.Validate(added.Body));

        var deleted = NwlNetworks.Delete(added.Body, "2");
        var removed = NwlValidator.Check(added.Body, deleted, new GraphicalEditScope("delete", 2));
        Assert.Contains(removed.Repairs, r => r.Contains("removed type 'BoxTreeBox'", StringComparison.Ordinal));
        Assert.Empty(NwlValidator.Validate(removed.Body));
    }

    [Fact]
    public void Faults_in_untouched_networks_are_not_repaired()
    {
        // The OR box's inputs are a mixed list: TwinCAT types every item; this one lost its t.
        var stored = Edit(Base(), r => BodyEdit.List(BodyEdit.Box(r, "OR"), "InputItems").Elements().First().SetAttributeValue("t", null));
        Assert.Contains(NwlValidator.Validate(stored), v => v.Rule == "list-typing");
        var edited = Edit(stored, r => BodyEdit.Field(BodyEdit.Networks(r)[0], "Title").Value = "\"Changed\"");
        var result = NwlValidator.Check(stored, edited);
        Assert.Empty(result.Repairs);
        Assert.Empty(result.Refused);
        Assert.Contains(result.Existing, v => v.Rule == "list-typing");
    }

    // ---- removal guard --------------------------------------------------------------------------------------

    [Fact]
    public void A_dropped_network_is_refused_unless_the_count_is_allowed()
    {
        var body = Base();
        var cut = NwlNetworks.Delete(body, "2");
        var refused = GraphicalWriteGuard.Check(body, cut);
        Assert.Contains("allowRemoval=1", refused.Refusal);
        Assert.Contains("network 2 'Delay'", refused.Refusal);
        Assert.Contains("bStart", refused.Refusal);
        Assert.Equal(1, refused.RemovalCount);

        Assert.NotNull(GraphicalWriteGuard.Check(body, cut, allowRemoval: 2).Refusal);
        var allowed = GraphicalWriteGuard.Check(body, cut, allowRemoval: 1);
        Assert.Null(allowed.Refusal);
        Assert.Contains(allowed.Warnings, w => w.StartsWith("Removed as allowed", StringComparison.Ordinal));
    }

    [Fact]
    public void Deleting_the_named_network_is_the_requested_removal()
    {
        var body = Base();
        var check = GraphicalWriteGuard.Check(body, NwlNetworks.Delete(body, "2"), new GraphicalEditScope("delete", 2));
        Assert.Null(check.Refusal);
        Assert.Equal(0, check.RemovalCount);
        Assert.Contains(check.Warnings, w => w.StartsWith("Removed as requested: network 2 'Delay'", StringComparison.Ordinal));
    }

    [Fact]
    public void Truncation_inside_a_network_is_refused_by_operand_name()
    {
        var twenty = string.Concat(Enumerable.Range(1, 20).Select(i => Operand($"bIn{i}")));
        var body = Complete(Nwl(Network(Assign("bOk", Operand("bA")), "Other"), Network(Assign("bQ", Box("AND", twenty)), "Wide")));
        var twelve = Edit(body, r =>
        {
            foreach (var input in BodyEdit.List(BodyEdit.Box(r, "AND"), "InputItems").Elements().Skip(12).ToList())
                input.Remove();
        });

        var whole = GraphicalWriteGuard.Check(body, twelve);
        Assert.Equal(9, whole.RemovalCount);   // 8 operands and one box with fewer inputs
        Assert.Contains("bIn13", whole.Refusal);
        Assert.Contains("20 -> 12 inputs", whole.Refusal);

        // The same through a network replace: the named network needs allowRemoval as well.
        var replaced = NwlNetworks.Replace(body, "2", NwlNetworks.Get(twelve, "2"));
        Assert.NotNull(GraphicalWriteGuard.Check(body, replaced, new GraphicalEditScope("replace", 2)).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(body, replaced, new GraphicalEditScope("replace", 2), allowRemoval: 9).Refusal);

        // A subtree three levels down: the box inside the AND loses its operand.
        var nested = Complete(Nwl(Network(Assign("bQ", Box("AND", Operand("bA") + Box("OR", Operand("bB") + Operand("bC"), callType: "Or", id: "4L"))))));
        var lost = Edit(nested, r => BodyEdit.List(BodyEdit.Box(r, "OR"), "InputItems").Elements().Last().Remove());
        var deep = GraphicalWriteGuard.Check(nested, lost);
        Assert.Contains("bC", deep.Refusal);
        Assert.Contains("box OR", deep.Refusal);
    }

    [Fact]
    public void A_renamed_operand_is_no_removal()
    {
        var body = Base();
        var renamed = Edit(body, r => BodyEdit.Field(BodyEdit.Operand(r, "bA"), "Operand").Value = "\"bA2\"");
        var check = GraphicalWriteGuard.Check(body, renamed);
        Assert.Null(check.Refusal);
        Assert.Equal(0, check.RemovalCount);
    }

    [Fact]
    public void A_network_replaced_by_a_copy_of_its_neighbour_is_a_change_not_a_delete()
    {
        var body = Base();
        // By content alone, network 2 replaced with a copy of network 3 could look like a delete plus an insert.
        var replaced = NwlNetworks.Replace(body, "2", NwlNetworks.Get(body, "3"));
        foreach (var result in new[] { NwlValidator.Check(body, replaced, new GraphicalEditScope("replace", 2)), NwlValidator.Check(body, replaced) })
        {
            Assert.False(result.Removal.Blocked, result.Removal.Message);
            Assert.Empty(result.Refused);
            Assert.Contains(result.Repairs, r => r.StartsWith("network 2:", StringComparison.Ordinal));
        }
    }
}

public sealed class CfcValidatorTests
{
    private static string Pin(string type, int id) =>
        $"""<o t="{type}"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">{id}L</v></o>""";

    private static string Input(int id, int pin, string text, int x, int y) =>
        $"""<o t="CFCInputElement">{Pin("CFCOutputPin", pin).Replace("<o t=\"CFCOutputPin\">", "<o n=\"Output\" t=\"CFCOutputPin\">")}<o n="Text" t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"{text}"</v><v n="Id">{pin + 1}L</v></o><v n="Bounds">"{x}, {y}, 0, 0"</v><v n="Id">{id}L</v></o>""";

    private static string Output(int id, int pin, string text, int x, int y) =>
        $"""<o t="CFCOutputElement">{Pin("CFCInputPinWithSetReset", pin).Replace("<o t=\"CFCInputPinWithSetReset\">", "<o n=\"Input\" t=\"CFCInputPinWithSetReset\">")}<o n="Text" t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"{text}"</v><v n="Id">{pin + 1}L</v></o><v n="Bounds">"{x}, {y}, 0, 0"</v><v n="Id">{id}L</v></o>""";

    private static string Connection(int id, int source, int dest) =>
        $"""<o t="CFCConnection"><v n="Bounds">"0, 0, 0, 0"</v><v n="SourcePinId">{source}L</v><v n="DestPinId">{dest}L</v><v n="Id">{id}L</v></o>""";

    private const string TimerBox =
        """<o t="CFCBoxElement"><o n="Inputs" t="CFCItemList"><l2 n="InnerList">""" +
        """<o t="CFCInputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">11L</v></o><o t="CFCInputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">12L</v></o>""" +
        """</l2></o><o n="Outputs" t="CFCItemList"><l2 n="InnerList"><o t="CFCOutputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">13L</v></o></l2></o>""" +
        """<o n="Texts" t="CFCItemList"><l2 n="InnerList">""" +
        """<o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"IN"</v><v n="Id">14L</v></o><o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"PT"</v><v n="Id">15L</v></o>""" +
        """<o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"Q"</v><v n="Id">16L</v></o><o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"TON"</v><v n="Id">17L</v></o>""" +
        """<o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"fbTimer1"</v><v n="Id">18L</v></o></l2></o>""" +
        """<v n="Bounds">"20, 3, 6, 4"</v><v n="KindOfCall" t="KindOfCall">FunctionBlock</v><v n="Id">10L</v></o>""";

    /// <summary>bStart into a TON, its Q into bDone, with a TypeList from the catalog.</summary>
    internal static string Base(string extraItems = "")
    {
        var body = """<CFC><XmlArchive><Data><o xml:space="preserve" t="CFCImplementationObject"><o n="Items" t="CFCItemList"><l2 n="InnerList">""" +
                   Input(1, 2, "bStart", 2, 4) + TimerBox + Connection(19, 2, 11) + Output(20, 21, "bDone", 40, 4) + Connection(23, 13, 21) + extraItems +
                   """</l2></o><v n="CanvasWidth">100</v><v n="CanvasHeight">50</v></o></Data><TypeList /></XmlArchive></CFC>""";
        return CfcValidator.Check(null, body).Body;
    }

    private const string Declaration = "FUNCTION_BLOCK FB_Sample\r\nVAR\r\n    fbTimer1 : TON;\r\n    bStart, bDone : BOOL;\r\nEND_VAR";

    private static string Edit(string body, Action<XElement> edit) => BodyEdit.Apply(body, edit);

    private static XElement Item(XElement root, string id)
        => root.Descendants("o").First(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == id));

    [Fact]
    public void A_complete_fixture_breaks_no_rule()
    {
        var body = Base();
        Assert.Empty(CfcValidator.Validate(body, Declaration));
        Assert.Contains("<Type n=\"CFCBoxElement\">", body);
        Assert.Null(GraphicalWriteGuard.Check(body, body, declaration: Declaration).Refusal);
    }

    public static TheoryData<string, string, Action<XElement>> EnforcedMutations() => new()
    {
        { "structure", "structure", r => r.Element("XmlArchive")!.Element("TypeList")!.Remove() },
        // Two pins with one Id: connections name pins by Id.
        { "pin Id reused", "duplicate-id", r => BodyEdit.Field(Item(r, "12L"), "Id").Value = "11L" },
        { "Id without L", "lexical", r => BodyEdit.Field(Item(r, "16L"), "Id").Value = "16" },
        { "source is the element, not its pin", "connection", r => BodyEdit.Field(Item(r, "19L"), "SourcePinId").Value = "1L" },
        { "source and destination swapped", "connection", r =>
            {
                var connection = Item(r, "23L");
                BodyEdit.Field(connection, "SourcePinId").Value = "21L";
                BodyEdit.Field(connection, "DestPinId").Value = "13L";
            } },
        { "connection to a removed pin", "connection", r => BodyEdit.Field(Item(r, "19L"), "DestPinId").Value = "99L" },
        { "second connection into an input", "one-per-input", r =>
            BodyEdit.List(BodyEdit.Field(r.Descendants("o").First(o => (string?)o.Attribute("t") == "CFCImplementationObject"), "Items"), "InnerList")
                .Add(XElement.Parse("""<o t="CFCConnection"><v n="Bounds">"0, 0, 0, 0"</v><v n="SourcePinId">2L</v><v n="DestPinId">21L</v><v n="Id">24L</v></o>""")) },
        { "input pin without a text", "box-texts", r =>
            BodyEdit.List(BodyEdit.Field(Item(r, "10L"), "Inputs"), "InnerList")
                .Add(XElement.Parse("""<o t="CFCInputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">25L</v></o>""")) },
        { "Bounds not four integers", "bounds", r => BodyEdit.Field(Item(r, "10L"), "Bounds").Value = "\"20, 3\"" },
        { "type the catalog lacks", "typelist", r => Item(r, "20L").SetAttributeValue("t", "CFCMadeUpElement") },
    };

    [Theory]
    [MemberData(nameof(EnforcedMutations))]
    public void Each_enforced_rule_refuses_the_edit_that_breaks_it(string name, string rule, Action<XElement> mutate)
    {
        var body = Base();
        var mutated = Edit(body, mutate);
        Assert.Contains(CfcValidator.Validate(mutated), v => v.Rule == rule);
        var result = CfcValidator.Check(body, mutated);
        Assert.True(result.Refused.Any(v => v.Rule == rule), $"{name}: not refused. Refused: {string.Join(" | ", result.Refused)}");
    }

    /// <summary>What XAE stores, builds and exports unchanged (reaction table, docs/GRAPHICAL_PROBES.md section 11) is a warning, not a refusal.</summary>
    public static TheoryData<string, string, Action<XElement>> WarnedMutations() => new()
    {
        { "text Id reused by an element", "duplicate-id", r => BodyEdit.Field(Item(r, "16L"), "Id").Value = "10L" },
        { "pin with a position", "bounds", r => BodyEdit.Field(Item(r, "11L"), "Bounds").Value = "\"3, 4, 0, 0\"" },
        { "text with a position", "bounds", r => BodyEdit.Field(Item(r, "14L"), "Bounds").Value = "\"3, 4, 20, 10\"" },
        { "one box text too many", "box-texts", r => BodyEdit.List(BodyEdit.Field(Item(r, "10L"), "Texts"), "InnerList")
            .Add(XElement.Parse("""<o t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"extra"</v><v n="Id">40L</v></o>""")) },
    };

    [Theory]
    [MemberData(nameof(WarnedMutations))]
    public void What_XAE_accepts_unchanged_is_a_warning(string name, string rule, Action<XElement> mutate)
    {
        var body = Base();
        var mutated = Edit(body, mutate);
        var result = CfcValidator.Check(body, mutated);
        Assert.True(result.Refused.Count == 0, $"{name}: refused: {string.Join(" | ", result.Refused)}");
        Assert.Contains(result.Warnings, v => v.Rule == rule);
    }

    [Fact]
    public void One_box_text_too_few_is_refused_because_XAE_leaves_the_pou_unbound()
    {
        var body = Base();
        var mutated = Edit(body, r => BodyEdit.List(BodyEdit.Field(Item(r, "10L"), "Texts"), "InnerList").Elements().First().Remove());
        Assert.Contains(CfcValidator.Check(body, mutated).Refused, v => v.Rule == "box-texts" && v.Text.Contains("unbound"));
    }

    private static string Composer(int id, string[] texts) =>
        $"""<o t="CFCComposerElement"><o n="Output" t="CFCOutputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">{id + 1}L</v></o>""" +
        $"""<o n="Inputs" t="CFCItemList"><l2 n="InnerList" cet="CFCInputPin">{Pin("CFCInputPin", id + 2).Replace(" t=\"CFCInputPin\"", "")}{Pin("CFCInputPin", id + 3).Replace(" t=\"CFCInputPin\"", "")}</l2></o>""" +
        $"""<o n="Texts" t="CFCItemList"><l2 n="InnerList" cet="CFCText">{string.Concat(texts.Select((t, i) => $"<o><v n=\"Bounds\">\"0, 0, 0, 0\"</v><v n=\"Text\">\"{t}\"</v><v n=\"Id\">{id + 4 + i}L</v></o>"))}</l2></o>""" +
        $"""<v n="Bounds">"60, 20, 0, 0"</v><v n="Id">{id}L</v></o>""";

    private static string Selector(int id, string[] texts) =>
        $"""<o t="CFCSelectorElement"><o n="Input" t="CFCInputPin"><v n="Bounds">"0, 0, 0, 0"</v><v n="Negated">false</v><v n="Id">{id + 1}L</v></o>""" +
        $"""<o n="Outputs" t="CFCItemList"><l2 n="InnerList" cet="CFCOutputPin">{Pin("CFCOutputPin", id + 2).Replace(" t=\"CFCOutputPin\"", "")}{Pin("CFCOutputPin", id + 3).Replace(" t=\"CFCOutputPin\"", "")}</l2></o>""" +
        $"""<o n="Texts" t="CFCItemList"><l2 n="InnerList" cet="CFCText">{string.Concat(texts.Select((t, i) => $"<o><v n=\"Bounds\">\"0, 0, 0, 0\"</v><v n=\"Text\">\"{t}\"</v><v n=\"Id\">{id + 4 + i}L</v></o>"))}</l2></o>""" +
        $"""<v n="Bounds">"60, 40, 0, 0"</v><v n="Id">{id}L</v></o>""";

    /// <summary>
    /// Probe 9: a composer's texts are the members, then the type; a selector's the type, then the members. Other
    /// orders or an empty type did not build or built other logic, so a new or changed one is refused.
    /// </summary>
    [Fact]
    public void Composer_and_selector_texts_must_name_the_structure_as_XAE_builds_it()
    {
        Assert.Empty(CfcValidator.Check(Base(), Base(Composer(60, ["a", "b", "ST_Pair"]) + Selector(70, ["ST_Pair", "a", "b"]))).Refused);
        Assert.Contains(CfcValidator.Check(Base(), Base(Composer(60, ["a", "b", "", "ST_Pair"]))).Refused, v => v.Rule == "composer-texts");
        Assert.Contains(CfcValidator.Check(Base(), Base(Composer(60, ["a", "b", ""]))).Refused, v => v.Rule == "composer-texts");
        Assert.Contains(CfcValidator.Check(Base(), Base(Selector(70, ["", "a", "b", "ST_Pair"]))).Refused, v => v.Rule == "selector-texts");
        Assert.Contains(CfcValidator.Check(Base(), Base(Selector(70, ["", "a", "b"]))).Refused, v => v.Rule == "selector-texts");
    }

    [Fact]
    public void Dangling_connections_TwinCAT_stored_do_not_block_an_unrelated_edit()
    {
        var stored = Base(Connection(30, 98, 99) + Connection(31, 2, 97));
        Assert.Equal(3, CfcValidator.Validate(stored).Count(v => v.Rule == "connection"));
        var edited = Edit(stored, r => BodyEdit.Field(BodyEdit.Field(Item(r, "1L"), "Text"), "Text").Value = "\"bStart2\"");
        var result = CfcValidator.Check(stored, edited);
        Assert.Empty(result.Refused);
        Assert.Equal(3, result.Existing.Count(v => v.Rule == "connection"));

        // A changed dangling connection is new.
        var changed = Edit(stored, r => BodyEdit.Field(Item(r, "30L"), "DestPinId").Value = "96L");
        Assert.Single(CfcValidator.Check(stored, changed).Refused, v => v.Rule == "connection");
    }

    /// <summary>
    /// A body with no stored version (a new object, an import) may carry the dangling connections TwinCAT stores: a
    /// pin Id that no object has is a warning there. A connection to a pin of the wrong kind is still refused.
    /// </summary>
    [Fact]
    public void A_new_body_with_a_dangling_connection_is_a_warning_and_a_wrong_pin_is_refused()
    {
        var dangling = Base(Connection(30, 98, 99));
        var fresh = CfcValidator.Check(null, dangling);
        Assert.Empty(fresh.Refused);
        Assert.Equal(2, fresh.Warnings.Count(v => v.Rule == "connection"));
        Assert.DoesNotContain(CfcValidator.Validate(dangling), v => v.Rule == "connection" && v.Action == GraphicalRuleAction.Enforce);

        var wrongKind = Base(Connection(30, 98, 2));
        Assert.Contains(CfcValidator.Check(null, wrongKind).Refused, v => v.Rule == "connection");
    }

    [Fact]
    public void Overlapping_elements_warn_only_when_the_edit_makes_them_overlap()
    {
        var stored = Edit(Base(), r => BodyEdit.Field(Item(r, "20L"), "Bounds").Value = "\"2, 4, 0, 0\"");   // bDone on top of bStart
        Assert.Contains(CfcValidator.Validate(stored), v => v.Rule == "overlap");
        var unrelated = Edit(stored, r => BodyEdit.Field(Item(r, "10L"), "Bounds").Value = "\"22, 3, 6, 4\"");
        var result = CfcValidator.Check(stored, unrelated);
        Assert.Empty(result.Refused);
        Assert.Empty(result.Warnings);
        Assert.Empty(result.Existing);

        var moved = Edit(Base(), r => BodyEdit.Field(Item(r, "10L"), "Bounds").Value = "\"2, 4, 6, 4\"");
        var introduced = CfcValidator.Check(Base(), moved);
        Assert.Empty(introduced.Refused);
        Assert.Single(introduced.Warnings, v => v.Rule == "overlap");
    }

    [Fact]
    public void A_sentinel_Id_and_feedback_are_not_refused_and_an_undeclared_instance_is_a_warning()
    {
        var sentinel = Edit(Base(), r =>
        {
            BodyEdit.Field(Item(r, "14L"), "Id").Value = "2147483646L";
            BodyEdit.Field(Item(r, "15L"), "Id").Value = "2147483646L";
        });
        Assert.Empty(CfcValidator.Validate(sentinel, Declaration));

        // An input element placed after the box, wired into the box: the connection runs against the element order.
        var feedback = Base(Input(50, 51, "bStart", 2, 10) + Connection(53, 51, 12));
        var violation = Assert.Single(CfcValidator.Validate(feedback, Declaration));
        Assert.Equal("feedback", violation.Rule);
        Assert.Equal(GraphicalRuleAction.Warn, violation.Action);

        var undeclared = CfcValidator.Validate(Base(), "FUNCTION_BLOCK FB_Sample\r\nVAR\r\nEND_VAR");
        Assert.Equal("instance", Assert.Single(undeclared).Rule);
    }

    [Fact]
    public void Removing_an_element_or_a_connection_needs_allowRemoval()
    {
        var body = Base();
        var noOutput = Edit(body, r =>
        {
            Item(r, "20L").Remove();
            Item(r, "23L").Remove();
        });
        var check = GraphicalWriteGuard.Check(body, noOutput);
        Assert.Equal(2, check.RemovalCount);
        Assert.Contains("output bDone", check.Refusal);
        Assert.Contains("2 -> 1 connections", check.Refusal);
        Assert.Null(GraphicalWriteGuard.Check(body, noOutput, allowRemoval: 2).Refusal);
    }

    [Fact]
    public void A_missing_TypeList_entry_is_repaired()
    {
        var body = Base();
        var withComment = Edit(body, r => BodyEdit.List(BodyEdit.Field(r.Descendants("o").First(o => (string?)o.Attribute("t") == "CFCImplementationObject"), "Items"), "InnerList")
            .Add(XElement.Parse("""<o t="CFCCommentElement"><o n="Text" t="CFCText"><v n="Bounds">"0, 0, 0, 0"</v><v n="Text">"note"</v><v n="Id">51L</v></o><v n="Bounds">"60, 2, 10, 2"</v><v n="Id">50L</v></o>""")));
        var result = CfcValidator.Check(body, withComment);
        Assert.Empty(result.Refused);
        Assert.Contains(result.Repairs, r => r.Contains("CFCCommentElement", StringComparison.Ordinal));
        Assert.Empty(CfcValidator.Validate(result.Body));
    }
}
