using System.Xml.Linq;
using Xunit;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The probe results (docs/GRAPHICAL_PROBES.md) applied to the renderer and the validators, checked on the bodies XAE
/// stored itself (Fixtures/Graphical/&lt;build&gt;) and on small synthetic bodies.
/// </summary>
public sealed class GraphicalProbeResultTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    public static TheoryData<string> Builds()
    {
        var data = new TheoryData<string>();
        foreach (var dir in Directory.GetDirectories(Folder))
            data.Add(Path.GetFileName(dir));
        return data;
    }

    public static TheoryData<string> Bodies()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(Folder, "*.xml", SearchOption.AllDirectories).Where(f => !f.EndsWith(".plcopen.xml", StringComparison.OrdinalIgnoreCase)))
            data.Add(Path.GetRelativePath(Folder, file));
        return data;
    }

    private static string Body(string relative) => File.ReadAllText(Path.Combine(Folder, relative));

    private static string Fixture(string build, string name) => Body(Path.Combine(build, name + ".xml"));

    // ---- every body XAE stored ------------------------------------------------------------------------------

    /// <summary>
    /// A body XAE wrote is accepted as a new object, as an identity write and as a native import, on the build that
    /// stored it. One exception: 3.1.4024 stores an FB output with a null name but leaves the POU out of the compile
    /// (section 14), so on that build the body is refused as new and accepted only as it is.
    /// </summary>
    [Theory]
    [MemberData(nameof(Bodies))]
    public void Every_body_XAE_stored_is_accepted_as_it_is(string relative)
    {
        var body = Body(relative);
        var build = TwinCatBuilds.Parse(relative.Split(Path.DirectorySeparatorChar)[0]);
        Assert.Null(GraphicalWriteGuard.Check(body, body, build: build).Refusal);
        var fresh = GraphicalWriteGuard.Check(null, body, build: build);
        if (relative.Contains("fb-output-null-name") && !TwinCatBuilds.Is4026OrLater(build))
        {
            Assert.Contains("null name", fresh.Refusal);
            return;
        }
        Assert.True(fresh.Refusal is null, fresh.Refusal);
        var violations = GraphicalBody.RootTagOf(body) switch
        {
            "NWL" => NwlValidator.Validate(body, build),
            "SFC" => SfcValidator.Validate(body),
            _ => CfcValidator.Validate(body),
        };
        Assert.DoesNotContain(violations, v => v.Action == GraphicalRuleAction.Enforce);
        Assert.DoesNotContain(violations, v => v.Rule is "flag-bits" or "typelist");
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void No_body_XAE_stored_shows_unknown_flags_or_unrendered_kinds(string relative)
    {
        var view = GraphicalCodeRenderer.Render(Body(relative))!;
        Assert.DoesNotContain("UNKNOWN FLAGS", view);
        Assert.DoesNotContain("unverified", view);
        Assert.DoesNotContain("unrendered CFCJumpElement", view);
        Assert.DoesNotContain("unrendered CFCLabelElement", view);
    }

    // ---- views of the captured bodies -----------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Builds))]
    public void Fbd_jump_label_and_return_render_as_control_flow(string build)
    {
        var view = GraphicalCodeRenderer.Render(Fixture(build, "fbd-jump-label-return-eneno"))!;
        Assert.Contains("IF bA THEN JMP lblSkip; END_IF;", view);
        Assert.Contains("[label lblSkip]", view);
        Assert.Contains("IF bD THEN RETURN; END_IF;", view);
        Assert.DoesNotContain("lblSkip :=", view);
        Assert.DoesNotContain("??? :=", view);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void Ld_jump_return_negated_contact_and_set_coil_render_as_stored(string build)
    {
        var view = GraphicalCodeRenderer.Render(Fixture(build, "ld-jump-label-return"))!;
        Assert.Contains("IF bA THEN JMP lblSkip; END_IF;", view);
        Assert.Contains("bOut1 := (bB AND NOT bC);", view);
        Assert.Contains("bOut2 S= bD;", view);
        Assert.Contains("IF bA THEN RETURN; END_IF;", view);
        Assert.DoesNotContain("RETURN :=", view);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void Cfc_jump_label_and_return_render_as_control_flow(string build)
    {
        var view = GraphicalCodeRenderer.Render(Fixture(build, "cfc-elements"))!;
        Assert.Contains("JMP lblCfc;", view);
        Assert.Contains("lblCfc:", view);
        Assert.Contains("RETURN;", view);
    }

    /// <summary>Value 3 on a contact is reset, not a negation (bits 1 and 2 are one field).</summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void A_reset_contact_is_not_shown_as_a_negation(string build)
    {
        var body = BodyEdit.Apply(Fixture(build, "ld-jump-label-return"), r =>
            BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "bC"), "Flags"), "Flags").Value = "3");
        var view = GraphicalCodeRenderer.Render(body)!;
        Assert.Contains("bC (* R *)", view);
        Assert.DoesNotContain("NOT bC", view);
        Assert.DoesNotContain("UNKNOWN FLAGS", view);
    }

    // ---- network edits on the captured bodies ---------------------------------------------------------------

    /// <summary>XAE's PLCopen import writes LValue=false on coils; a copy of such a network is not refused.</summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void A_copied_network_of_an_XAE_body_is_accepted(string build)
    {
        var fbd = Fixture(build, "fbd-jump-label-return-eneno");
        // Network 3 carries the label: a copy of it is a duplicate label, refused by its own rule.
        foreach (var k in new[] { "1", "2" })
        {
            var copied = NwlNetworks.Insert(fbd, 0, NwlNetworks.Get(fbd, k));
            var check = GraphicalWriteGuard.Check(fbd, copied, new GraphicalEditScope("insert", 4));
            Assert.True(check.Refusal is null, $"network {k}: {check.Refusal}");
        }
        var without = NwlNetworks.Delete(fbd, "2");
        Assert.Null(GraphicalWriteGuard.Check(without, fbd, new GraphicalEditScope("insert", 2)).Refusal);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_duplicate_label_and_a_jump_without_its_label_are_refused(string build)
    {
        var ld = Fixture(build, "ld-jump-label-return");

        // Network 3 holds label lblSkip; a copy of it makes the label a duplicate (C0116).
        var duplicate = NwlNetworks.Insert(ld, 0, NwlNetworks.Get(ld, "3"));
        var refused = GraphicalWriteGuard.Check(ld, duplicate, new GraphicalEditScope("insert", 5)).Refusal;
        Assert.Contains("C0116", refused);

        // Deleting the labelled network leaves the jump in network 1 without a target (C0117).
        var deleted = NwlNetworks.Delete(ld, "3");
        var check = GraphicalWriteGuard.Check(ld, deleted, new GraphicalEditScope("delete", 3));
        Assert.Contains("C0117", check.Refusal);
        Assert.Contains("lblSkip", check.Refusal);

        // A cleared label is refused for the same reason, and the guard names the cleared label.
        var cleared = BodyEdit.Apply(ld, r => BodyEdit.Field(BodyEdit.Networks(r)[2], "Label").Value = "\"\"");
        var clearedCheck = GraphicalWriteGuard.Check(ld, cleared);
        Assert.Contains("C0117", clearedCheck.Refusal);
        Assert.Contains(clearedCheck.Removals, r => r.Contains("label 'lblSkip' cleared"));
    }

    // ---- flags and flag rules -------------------------------------------------------------------------------

    [Fact]
    public void Jump_and_return_coils_are_known_bits_and_other_bits_are_reported()
    {
        static IReadOnlyList<GraphicalViolation> Rules(int flags, bool coil)
        {
            var network = coil
                ? Network(Assign("lblA", Operand("bA"), flags: flags)) + Network(Assign("bQ", Operand("bB")), label: "lblA")
                : Network(Assign("bQ", Box("AND", Operand("bA", flags) + Operand("bB"))), label: "lblA");
            var body = Complete(Nwl(network));
            return NwlValidator.Check(null, body).Warnings;
        }

        Assert.Empty(Rules(4, coil: true));
        Assert.Empty(Rules(8, coil: true));
        Assert.Contains(Rules(4, coil: false), v => v.Rule == "flag-bits" && v.Message.Contains("ignores", StringComparison.Ordinal));
        Assert.Contains(Rules(64, coil: true), v => v.Rule == "flag-bits" && v.Message.Contains("ignores", StringComparison.Ordinal));
        Assert.Contains(Rules(12, coil: true), v => v.Rule == "flag-bits" && v.Message.Contains("at once", StringComparison.Ordinal));
        Assert.Contains(Rules(128, coil: true), v => v.Rule == "flag-bits" && v.Message.Contains("not known", StringComparison.Ordinal));
    }

    /// <summary>A reset slot next to a negated operand is not a double negation.</summary>
    [Fact]
    public void A_reset_input_slot_next_to_a_negated_operand_is_not_a_negation_pair()
    {
        var body = Complete(Nwl(Network(Assign("bQ", Box("AND", Operand("bA", 1) + Operand("bB"), inputFlags: [3, 0])))));
        var violations = NwlValidator.Validate(body);
        Assert.DoesNotContain(violations, v => v.Rule == "double-negation");
        Assert.Contains(violations, v => v.Rule == "negation-both" && v.Message.Contains("set or reset", StringComparison.Ordinal));
    }

    // ---- removal guard --------------------------------------------------------------------------------------

    private static string FourNetworks() => Complete(Nwl(
        Network(Assign("bQ1", Operand("bA")), "A"),
        Network(Assign("bQ2", Box("AND", Operand("x2") + Operand("b1"))), "B"),
        Network(Assign("bQ3", Operand("bC")), "C"),
        Network(Assign("bQ4", Operand("bD")), "D")));

    [Fact]
    public void Reordering_networks_is_not_a_removal()
    {
        var body = FourNetworks();
        var reordered = BodyEdit.Apply(body, r =>
        {
            var networks = BodyEdit.Networks(r);
            networks[1].Remove();
            networks[2].AddAfterSelf(networks[1]);
        });
        Assert.NotEqual(body, reordered);
        var check = GraphicalWriteGuard.Check(body, reordered);
        Assert.True(check.Refusal is null, check.Refusal);
        Assert.Equal(0, check.RemovalCount);
        Assert.Empty(check.Repairs);
    }

    [Fact]
    public void A_dropped_flag_and_a_cut_comment_count_as_removals()
    {
        var body = BodyEdit.Apply(FourNetworks(), r =>
        {
            BodyEdit.Field(BodyEdit.Networks(r)[1], "Comment").Value = "\"" + new string('c', 200) + "\"";
            BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "x2"), "Flags"), "Flags").Value = "1";
        });

        var noNegation = BodyEdit.Apply(body, r => BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "x2"), "Flags"), "Flags").Value = "0");
        var flagCheck = GraphicalWriteGuard.Check(body, noNegation);
        Assert.Equal(1, flagCheck.RemovalCount);
        Assert.Contains(flagCheck.Removals, r => r.Contains("negation on x2"));
        Assert.NotNull(flagCheck.Refusal);
        Assert.Null(GraphicalWriteGuard.Check(body, noNegation, allowRemoval: 1).Refusal);

        var cut = BodyEdit.Apply(body, r => BodyEdit.Field(BodyEdit.Networks(r)[1], "Comment").Value = "\"Interlock\"");
        var cutCheck = GraphicalWriteGuard.Check(body, cut);
        Assert.Equal(1, cutCheck.RemovalCount);
        Assert.Contains(cutCheck.Removals, r => r.Contains("comment cut from 200 to 9 characters"));

        var title = BodyEdit.Apply(body, r => BodyEdit.Field(BodyEdit.Networks(r)[0], "Title").Value = "\"\"");
        Assert.Contains(GraphicalWriteGuard.Check(body, title).Removals, r => r.Contains("title 'A' cleared"));

        // A longer comment or a flag that only gains bits removes nothing.
        var longer = BodyEdit.Apply(body, r => BodyEdit.Field(BodyEdit.Networks(r)[1], "Comment").Value = "\"" + new string('c', 300) + "\"");
        Assert.Equal(0, GraphicalWriteGuard.Check(body, longer).RemovalCount);
        var edge = BodyEdit.Apply(body, r => BodyEdit.Field(BodyEdit.Field(BodyEdit.Operand(r, "x2"), "Flags"), "Flags").Value = "17");
        Assert.Equal(0, GraphicalWriteGuard.Check(body, edge).RemovalCount);
    }

    // ---- differential ---------------------------------------------------------------------------------------

    /// <summary>A fault of the stored network does not carry over to different logic written at the same place.</summary>
    [Fact]
    public void A_rewritten_network_does_not_inherit_the_old_faults()
    {
        static string WithEn(string boxType, string a, string b) => Complete(Nwl(
            Network(Assign("bQ1", Box(boxType, Operand(a) + Operand(b), en: true, callType: boxType == "AND" ? "And" : "Or")), "One")));

        var stored = WithEn("AND", "bA", "bB");
        Assert.Contains(NwlValidator.Validate(stored), v => v.Rule == "en");

        // The same box with other inputs: the fault stays the stored one.
        Assert.Empty(NwlValidator.Check(stored, WithEn("AND", "bC", "bD"), new GraphicalEditScope("replace", 1)).Refused);

        // Another box at the same place: the fault is new.
        var rewritten = NwlValidator.Check(stored, WithEn("OR", "bX", "bY"), new GraphicalEditScope("replace", 1));
        Assert.Contains(rewritten.Refused, v => v.Rule == "en");
    }

    // ---- type catalog ---------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Builds))]
    public void Cfc_jump_and_label_can_be_added_to_a_body_that_has_none(string build)
    {
        var cfc = Fixture(build, "cfc-elements");
        var without = BodyEdit.Apply(cfc, r =>
        {
            foreach (var element in r.Descendants("o").Where(o => (string?)o.Attribute("t") is "CFCJumpElement" or "CFCLabelElement").ToList())
                element.Remove();
            foreach (var type in r.Descendants("Type").Where(t => (string?)t.Attribute("n") is "CFCJumpElement" or "CFCLabelElement").ToList())
                type.Remove();
        });
        var check = GraphicalWriteGuard.Check(without, cfc);
        Assert.True(check.Refusal is null, check.Refusal);

        // Added back without TypeList entries: the server adds them from the catalog.
        var noTypes = BodyEdit.Apply(cfc, r =>
        {
            foreach (var type in r.Descendants("Type").Where(t => (string?)t.Attribute("n") is "CFCJumpElement" or "CFCLabelElement").ToList())
                type.Remove();
        });
        var repaired = GraphicalWriteGuard.Check(without, noTypes);
        Assert.True(repaired.Refusal is null, repaired.Refusal);
        Assert.Contains(repaired.Repairs, r => r.Contains("CFCJumpElement"));
    }

    // ---- SFC ------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Builds))]
    public void An_sfc_write_is_validated_and_the_earlier_rule_stays_available(string build)
    {
        var sfc = Fixture(build, "sfc-all-constructs");
        Assert.Null(GraphicalWriteGuard.Check(sfc, sfc).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(sfc, GraphicalXml.Minify(sfc)).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(null, sfc).Refusal);

        // Rename the initial step and the jump to it: listed as attribute changes.
        var renamed = BodyEdit.Apply(sfc, r =>
        {
            foreach (var v in r.Descendants("v").Where(v => (string?)v.Attribute("n") == "Value" && v.Value == "\"Init\""))
                v.Value = "\"Start\"";
        });
        var check = GraphicalWriteGuard.Check(sfc, renamed);
        Assert.True(check.Refusal is null, check.Refusal);
        Assert.Contains(check.Warnings, w => w.Contains("\"Init\" -> \"Start\"", StringComparison.Ordinal));

        // A value that loses its quotes is refused.
        var unquoted = BodyEdit.Apply(sfc, r =>
            r.Descendants("v").First(v => (string?)v.Attribute("n") == "Value" && v.Value == "\"Init\"").Value = "Start");
        Assert.StartsWith("SFC:", GraphicalWriteGuard.Check(sfc, unquoted).Refusal);

        // A removed step leaves its parallel branch empty: refused, and counted by the removal guard.
        var removed = BodyEdit.Apply(sfc, r => r.Descendants("o").Last(o => (string?)o.Attribute("t") == "SFCStep" || IsStepItem(o)).Remove());
        var refusal = GraphicalWriteGuard.Check(sfc, removed).Refusal;
        Assert.Contains("is empty", refusal);
        Assert.Contains("allowRemoval=1", refusal);

        // The earlier rule refuses any structural change, even a valid one.
        Assert.Contains("structure", SfcWriteRule.CheckAttributeValuesOnly(sfc, removed).Refusal);
        Assert.Null(SfcWriteRule.CheckAttributeValuesOnly(sfc, renamed).Refusal);
        Assert.NotNull(SfcWriteRule.CheckAttributeValuesOnly(null, sfc).Refusal);
    }

    private static bool IsStepItem(XElement o) => o.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("cet") == "SFCStep";
}
