using System.Xml.Linq;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>Shared helpers for the SFC tests: the fixtures XAE stored (both builds) and the outline of a body.</summary>
internal static class Sfc
{
    public static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    public static readonly string[] Names =
        ["sfc-step-transition-jump", "sfc-alternative-branch", "sfc-parallel-branch", "sfc-action-association", "sfc-all-constructs"];

    public static string Fixture(string build, string name) => File.ReadAllText(Path.Combine(Folder, build, name + ".xml"));

    public static TheoryData<string> Builds()
    {
        var data = new TheoryData<string>();
        foreach (var dir in Directory.GetDirectories(Folder))
            data.Add(Path.GetFileName(dir));
        return data;
    }

    public static TheoryData<string, string> Bodies()
    {
        var data = new TheoryData<string, string>();
        foreach (var dir in Directory.GetDirectories(Folder))
        {
            foreach (var name in Names)
                data.Add(Path.GetFileName(dir), name);
        }
        return data;
    }

    /// <summary>The view's lines without the trailing line end.</summary>
    public static string[] Outline(string body) => GraphicalCodeRenderer.Render(body)!.Replace("\r\n", "\n").TrimEnd().Split('\n');

    public static string? TypeOf(XElement o) => (string?)o.Attribute("t") ?? (o.Parent is { Name.LocalName: "l2" } list ? (string?)list.Attribute("cet") : null);

    public static string? FieldValue(XElement o, string name) => o.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == name)?.Value;

    public static IEnumerable<XElement> Objects(XElement root, string type) => root.Descendants("o").Where(o => TypeOf(o) == type);

    /// <summary>The value of an attribute without quotes; null when the element does not have it.</summary>
    public static string? Read(XElement element, string guid)
    {
        var attribute = element.Elements("l2").FirstOrDefault(l => (string?)l.Attribute("n") == "Attributes")?.Elements("o")
            .FirstOrDefault(a => a.Elements("v").First(v => (string?)v.Attribute("n") == "AttributeId").Value.Contains(guid, StringComparison.OrdinalIgnoreCase));
        return attribute?.Elements("o").First().Elements("v").First(v => (string?)v.Attribute("n") == "Value").Value.Trim('"');
    }

    /// <summary>The first step (or other element) whose Name attribute is <paramref name="name"/>.</summary>
    public static XElement Named(XElement root, string type, string name) => Objects(root, type).First(o => Read(o, SfcAttributeIds.Name) == name);

    /// <summary>The branch of a chart that is (or is not) parallel.</summary>
    public static XElement Branch(XElement root, bool parallel) => Objects(root, "SFCBranch").First(b => (Read(b, SfcAttributeIds.Parallel) == "TRUE") == parallel);

    public static XElement AttributeValue(XElement element, string guid)
        => element.Elements("l2").First(l => (string?)l.Attribute("n") == "Attributes").Elements("o")
            .First(a => a.Elements("v").First(v => (string?)v.Attribute("n") == "AttributeId").Value.Contains(guid, StringComparison.OrdinalIgnoreCase))
            .Elements("o").First().Elements("v").First(v => (string?)v.Attribute("n") == "Value");

    public static void SetAttribute(XElement element, string guid, string value) => AttributeValue(element, guid).Value = "\"" + value + "\"";
}

/// <summary>The SFC model and view on the bodies XAE stored (docs/GRAPHICAL_PROBES.md, section 10).</summary>
public sealed class SfcModelAndViewTests
{
    private const string AllConstructs =
        """
        INITIAL_STEP Init
            ACTION N ActRun
        ALTERNATIVE_BRANCH {
          branch 1:
              TRANSITION bB
            STEP StepA
              TRANSITION bC
          branch 2:
              TRANSITION bD
            STEP StepB
              TRANSITION bA
        }
        STEP StepC
          TRANSITION bB
        PARALLEL_BRANCH {
          branch 1:
            STEP StepD
          branch 2:
            STEP StepE
        }
          TRANSITION bC
          JUMP Init
        """;

    [Theory]
    [MemberData(nameof(Sfc.Bodies), MemberType = typeof(Sfc))]
    public void Every_fixture_parses_and_writes_back_unchanged(string build, string name)
    {
        var body = Sfc.Fixture(build, name);
        var document = SfcDocument.Parse(body);
        Assert.Equal(body.TrimEnd(), document.Serialize());
        Assert.NotNull(document.Main);
        Assert.Single(document.Steps, s => s.IsInitial);
    }

    [Theory]
    [MemberData(nameof(Sfc.Bodies), MemberType = typeof(Sfc))]
    public void Every_fixture_renders_without_unread_values_or_violations(string build, string name)
    {
        var view = GraphicalCodeRenderer.RenderView(Sfc.Fixture(build, name))!;
        Assert.Equal(0, view.NotRenderedCount);
        Assert.DoesNotContain("VIOLATION", view.Text);
        Assert.DoesNotContain("WARNING", view.Text);
        Assert.DoesNotContain("unrendered", view.Text);
        Assert.DoesNotContain("attr ", view.Text);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void The_outline_shows_every_construct(string build)
    {
        Assert.Equal(AllConstructs.Replace("\r\n", "\n").Split('\n'), Sfc.Outline(Sfc.Fixture(build, "sfc-all-constructs")));
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bA", "STEP Run", "  TRANSITION bB", "  JUMP Init"],
            Sfc.Outline(Sfc.Fixture(build, "sfc-step-transition-jump")));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void The_model_reads_branches_in_both_list_typings(string build)
    {
        var document = SfcDocument.Parse(Sfc.Fixture(build, "sfc-all-constructs"));
        var root = document.Main!.Elements;
        Assert.Equal([SfcKind.Step, SfcKind.Branch, SfcKind.Step, SfcKind.Transition, SfcKind.Branch, SfcKind.Transition, SfcKind.Jump], root.Select(e => e.Kind));
        var alternative = (SfcBranch)root[1];
        var parallel = (SfcBranch)root[4];
        Assert.False(alternative.Parallel);
        Assert.True(parallel.Parallel);
        Assert.Equal(["bB", "StepA", "bC"], alternative.Segments[0].Elements.Select(e => e.Name));
        Assert.Equal(["StepD"], parallel.Segments[0].Elements.Select(e => e.Name));
        var association = Assert.Single(((SfcStep)root[0]).Associations);
        Assert.Equal(("ActRun", "N", (string?)null), (association.Action, association.Qualifier, association.Time));
        Assert.Equal(["Init", "StepA", "StepB", "StepC", "StepD", "StepE"], document.Steps.Select(s => s.Name));
    }

    /// <summary>The segments of a branch are found wherever they are stored, so branch content never disappears.</summary>
    [Fact]
    public void Branch_content_shows_in_every_container_shape()
    {
        foreach (var name in new[] { "31-A.xml", "31-B.xml", "32-A.xml", "32-B.xml" })
        {
            var view = GraphicalCodeRenderer.Render(GraphicalRenderAuditTests.Fixture(name))!;
            Assert.Contains("STEP Fill", view);
            Assert.Contains("STEP Heat", view);
            Assert.DoesNotContain("unrendered SFCBranch", view);
        }
        // Pair 31 is one chart in two container shapes: the same view.
        Assert.Equal(GraphicalCodeRenderer.Render(GraphicalRenderAuditTests.Fixture("31-A.xml")), GraphicalCodeRenderer.Render(GraphicalRenderAuditTests.Fixture("31-B.xml")));
        Assert.Contains("PARALLEL_BRANCH", GraphicalCodeRenderer.Render(GraphicalRenderAuditTests.Fixture("32-B.xml")));
        Assert.Contains("ALTERNATIVE_BRANCH", GraphicalCodeRenderer.Render(GraphicalRenderAuditTests.Fixture("32-A.xml")));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Items_typed_on_themselves_render_like_items_typed_by_their_list(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var retyped = BodyEdit.Apply(body, r =>
        {
            foreach (var list in r.Descendants("l2").Where(l => (string?)l.Attribute("cet") is "SFCSegment" or "SFCStep").ToList())
            {
                foreach (var item in list.Elements("o"))
                    item.SetAttributeValue("t", (string)list.Attribute("cet")!);
                list.Attribute("cet")!.Remove();
            }
        });
        Assert.Equal(Sfc.Outline(body), Sfc.Outline(retyped));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Known_attributes_show_by_meaning_and_unknown_ones_by_guid(string build)
    {
        var body = BodyEdit.Apply(Sfc.Fixture(build, "sfc-all-constructs"), r =>
        {
            var step = Sfc.Named(r, "SFCStep", "StepC");
            Sfc.SetAttribute(step, SfcAttributeIds.MinTime, "T#1S");
            Sfc.SetAttribute(step, SfcAttributeIds.MaxTime, "T#9S");
            Sfc.SetAttribute(step, SfcAttributeIds.EntryAction, "ActIn");
            Sfc.SetAttribute(step, SfcAttributeIds.Exclude, "TRUE");
            Sfc.SetAttribute(step, SfcAttributeIds.Comment, "waits here");
            var list = step.Elements("l2").First(l => (string?)l.Attribute("n") == "Attributes");
            list.Add(XElement.Parse("""<o><v n="AttributeId">{12345678-1234-1234-1234-123456789abc}</v><o n="Value" t="StringValue"><v n="Value">"x"</v><v n="DefaultValue">""</v></o><v n="Id">900L</v><v n="IdParent">87L</v></o>"""));
            Sfc.SetAttribute(Sfc.Objects(r, "SFCTransition").First(), SfcAttributeIds.Monitoring, "1");
        });
        var view = GraphicalCodeRenderer.Render(body)!;
        Assert.Contains("STEP StepC (* EXCLUDED from build *)", view);
        Assert.Contains("ENTRY_ACTION ActIn", view);
        Assert.Contains("MIN_TIME T#1S", view);
        Assert.Contains("MAX_TIME T#9S", view);
        Assert.Contains("// waits here", view);
        Assert.Contains("attr {12345678-1234-1234-1234-123456789abc} = \"x\"", view);
        Assert.Contains("(* monitoring Variable *)", view);
        Assert.DoesNotContain("NOT RENDERED", view);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Root_segment_attributes_xae_adds_on_a_reload_are_rendered(string build)
    {
        // XAE added Name, Comment and Exclude to the root segment of a chart after a reload (live acceptance, both builds).
        static string Attribute(string guid, string type, string value, string def, int id) =>
            $"""<o><v n="AttributeId">{guid}</v><o n="Value" t="{type}"><v n="Value">"{value}"</v><v n="DefaultValue">"{def}"</v></o><v n="Id">{id}L</v><v n="IdParent">ROOT</v></o>""";
        string WithRoot(string name, string comment, string exclude) => BodyEdit.Apply(Sfc.Fixture(build, "sfc-step-transition-jump"), r =>
        {
            var root = r.Descendants("o").First(o => (string?)o.Attribute("n") == "Root");
            var rootId = root.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value;
            var list = XElement.Parse("<l2 n=\"Attributes\" cet=\"SFCAttribute\">" +
                Attribute("{38391c6d-6d4a-42f8-8ee7-9f45e5adafa8}", "StringValue", name, "", 990001) +
                Attribute("{7d894980-aeea-405c-a0f6-e2b26429c58f}", "StringValue", comment, "", 990002) +
                Attribute("{01580b27-6378-448b-8ecb-0e4b795b58d6}", "BoolValue", exclude, "FALSE", 990003) + "</l2>");
            foreach (var parent in list.Descendants("v").Where(v => v.Value == "ROOT"))
                parent.Value = rootId;
            root.Elements("o").First(o => (string?)o.Attribute("n") == "ElementList").AddAfterSelf(list);
        });

        var plain = GraphicalCodeRenderer.Render(Sfc.Fixture(build, "sfc-step-transition-jump"))!;
        Assert.Equal(plain, GraphicalCodeRenderer.Render(WithRoot("", "", "FALSE")));
        var shown = GraphicalCodeRenderer.Render(WithRoot("Chart1", "a note", "TRUE"))!;
        Assert.Contains("(* chart: name Chart1, comment a note, Exclude = TRUE *)", shown);
        Assert.DoesNotContain("NOT RENDERED", shown);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Embedded_bodies_render_with_their_own_language(string build)
    {
        var fbd = File.ReadAllText(Path.Combine(Sfc.Folder, build, "fbd-jump-label-return-eneno.xml"));
        var body = BodyEdit.Apply(Sfc.Fixture(build, "sfc-step-transition-jump"), r =>
        {
            var init = Sfc.Named(r, "SFCStep", "Init");
            init.Elements("n").First(n => (string?)n.Attribute("n") == "EmbeddedEntryAction")
                .ReplaceWith(XElement.Parse("""<o n="EmbeddedEntryAction" t="EmbeddedBody"><v n="Text">"bOut1 := TRUE;"</v></o>"""));
            var run = Sfc.Named(r, "SFCStep", "Run");
            run.Elements("n").First(n => (string?)n.Attribute("n") == "EmbeddedMainAction")
                .ReplaceWith(new XElement("o", new XAttribute("n", "EmbeddedMainAction"), new XAttribute("t", "EmbeddedBody"), GraphicalXml.Parse(fbd)));
            run.Elements("n").First(n => (string?)n.Attribute("n") == "EmbeddedExitAction")
                .ReplaceWith(XElement.Parse("""<o n="EmbeddedExitAction" t="Mystery"><v n="Guid">"x"</v></o>"""));
        });
        var view = GraphicalCodeRenderer.Render(body)!;
        Assert.Contains("EntryAction (embedded ST):", view);
        Assert.Contains("bOut1 := TRUE;", view);
        Assert.Contains("MainAction (embedded FBD):", view);
        foreach (var line in GraphicalCodeRenderer.Render(fbd)!.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).Take(3))
            Assert.Contains(line, view);
        Assert.Contains("ExitAction (embedded, Mystery)", view);
        Assert.Contains("NOT RENDERED: 1 x Mystery.Guid", view);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Structural_violations_are_marked_in_the_outline(string build)
    {
        var body = BodyEdit.Apply(Sfc.Fixture(build, "sfc-all-constructs"), r =>
        {
            Sfc.SetAttribute(Sfc.Named(r, "SFCStep", "StepC"), SfcAttributeIds.InitStep, "TRUE");
            Sfc.SetAttribute(Sfc.Objects(r, "SFCJump").Single(), SfcAttributeIds.Name, "Nowhere");
        });
        var lines = Sfc.Outline(body);
        Assert.StartsWith("(* VIOLATION: the chart has 2 initial steps", lines[0]);
        Assert.Contains("INITIAL_STEP StepC", lines);
        var jump = Array.IndexOf(lines, "  JUMP Nowhere");
        Assert.Contains("goes to Nowhere", lines[jump + 1]);
    }

    /// <summary>Every attribute value of every fixture that is flipped changes the view (or its footer).</summary>
    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Every_attribute_change_shows_in_the_view(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var view = GraphicalCodeRenderer.Render(body);
        var count = GraphicalXml.Parse(body).Descendants("v").Count(v => (string?)v.Attribute("n") == "Value" && v.Parent?.Attribute("t") is not null);
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var flipped = BodyEdit.Apply(body, r =>
            {
                var value = r.Descendants("v").Where(v => (string?)v.Attribute("n") == "Value" && v.Parent?.Attribute("t") is not null).ElementAt(index);
                value.Value = value.Value switch
                {
                    "\"TRUE\"" => "\"FALSE\"",
                    "\"FALSE\"" => "\"TRUE\"",
                    "\"0\"" => "\"2\"",
                    "\"\"" => "\"Changed\"",
                    var other => other.Insert(other.Length - 1, "X"),
                };
            });
            Assert.True(view != GraphicalCodeRenderer.Render(flipped), $"Changing attribute value {i} does not change the view.");
        }
    }
}

/// <summary>The SFC rules of the hardening plan (section 4.4): each one has a mutation it catches.</summary>
public sealed class SfcValidatorTests
{
    [Theory]
    [MemberData(nameof(Sfc.Bodies), MemberType = typeof(Sfc))]
    public void Every_fixture_is_accepted_as_identity_and_as_a_new_body(string build, string name)
    {
        var body = Sfc.Fixture(build, name);
        Assert.Empty(SfcValidator.Validate(body));
        Assert.Null(GraphicalWriteGuard.Check(body, body).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(null, body).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(body, GraphicalXml.Minify(body)).Refusal);
        Assert.Empty(GraphicalWriteGuard.Check(null, body).Repairs);
    }

    [Theory]
    [MemberData(nameof(Sfc.Bodies), MemberType = typeof(Sfc))]
    public void The_required_types_are_the_types_XAE_lists(string build, string name)
    {
        var root = GraphicalXml.Parse(Sfc.Fixture(build, name));
        var listed = root.Element("XmlArchive")!.Element("TypeList")!.Elements("Type").Select(t => (string)t.Attribute("n")!).Order(StringComparer.Ordinal);
        Assert.Equal(listed, SfcValidator.RequiredTypes(root.Element("XmlArchive")!.Element("Data")!.Element("o")!));
    }

    public static TheoryData<string, string, string> Mutations()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var build in Directory.GetDirectories(Sfc.Folder).Select(Path.GetFileName))
        {
            foreach (var (mutation, rule) in new[]
                     {
                         ("two initial steps", "initial-step"), ("no initial step", "initial-step"), ("step name not an identifier", "step-name"),
                         ("duplicate step name", "step-name"), ("two steps in a row", "sequence"), ("two transitions in a row", "sequence"),
                         ("element after a jump", "sequence"), ("jump after a step", "sequence"), ("chart starts with a transition", "sequence"),
                         ("jump to a missing step", "jump-target"), ("alternative branch starting with a step", "branch-shape"),
                         ("parallel branch starting with a transition", "branch-shape"), ("branch with one branch", "branch-shape"),
                         ("empty branch", "branch-shape"), ("empty transition condition", "transition-condition"), ("unknown qualifier", "qualifier"),
                         ("timed qualifier without time", "qualifier"), ("empty action name", "action"), ("unknown field", "fields"),
                         ("missing field", "fields"), ("unquoted value", "attribute"), ("bool value", "attribute"), ("duplicate attribute", "attribute"),
                         ("duplicate id", "ids"), ("wrong IdParent", "ids"), ("list typing", "list-typing"), ("duplicate type in TypeList", "typelist"),
                         ("unknown element kind", "element-kind"), ("step in a branch list", "element-kind"),
                     })
                data.Add(build!, mutation, rule);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Mutations))]
    public void Each_rule_catches_its_mutation(string build, string mutation, string rule)
    {
        var name = mutation switch
        {
            "two transitions in a row" or "element after a jump" or "jump after a step" or "chart starts with a transition" => "sfc-step-transition-jump",
            _ => "sfc-all-constructs",
        };
        var body = Sfc.Fixture(build, name);
        var mutated = BodyEdit.Apply(body, r => Mutate(r, mutation));
        Assert.NotEqual(body, mutated);
        var check = SfcValidator.Check(body, mutated, allowRemoval: null);
        Assert.True(check.Refused.Any(v => v.Rule == rule), $"{mutation}: {string.Join(" | ", check.Refused.Select(v => v.Rule + ": " + v.Text))}");
        Assert.Contains(SfcValidator.Validate(mutated), v => v.Rule == rule);
        Assert.StartsWith("SFC:", GraphicalWriteGuard.Check(body, mutated).Refusal);
    }

    private static void Mutate(XElement r, string mutation)
    {
        XElement Step(string name) => Sfc.Named(r, "SFCStep", name);
        XElement Transition(string condition) => Sfc.Named(r, "SFCTransition", condition);
        XElement RootTransition(string condition) => Sfc.Objects(r, "SFCTransition").Last(t => Sfc.Read(t, SfcAttributeIds.Name) == condition);
        XElement Branch(bool parallel) => Sfc.Branch(r, parallel);
        XElement Segments(XElement branch) => branch.Elements("o").First().Elements("l2").First();

        switch (mutation)
        {
            case "two initial steps": Sfc.SetAttribute(Step("StepC"), SfcAttributeIds.InitStep, "TRUE"); break;
            case "no initial step": Sfc.SetAttribute(Step("Init"), SfcAttributeIds.InitStep, "FALSE"); break;
            case "step name not an identifier": Sfc.SetAttribute(Step("StepA"), SfcAttributeIds.Name, "1Step"); break;
            case "duplicate step name": Sfc.SetAttribute(Step("StepB"), SfcAttributeIds.Name, "StepA"); break;
            case "two steps in a row": RootTransition("bB").Remove(); break; // the root transition after StepC: StepC, parallel branch
            case "two transitions in a row": Step("Run").Remove(); break;
            case "element after a jump": Sfc.Objects(r, "SFCJump").Single().AddAfterSelf(new XElement(Transition("bB"))); break;
            case "jump after a step":
                var jump = Sfc.Objects(r, "SFCJump").Single();
                jump.Remove();
                Step("Run").AddAfterSelf(jump);
                Transition("bB").Remove();
                break;
            case "chart starts with a transition": Step("Init").Remove(); break;
            case "jump to a missing step": Sfc.SetAttribute(Sfc.Objects(r, "SFCJump").Single(), SfcAttributeIds.Name, "Nowhere"); break;
            case "alternative branch starting with a step": Transition("bB").Remove(); break;
            case "parallel branch starting with a transition":
                Sfc.SetAttribute(Branch(parallel: false), SfcAttributeIds.Parallel, "TRUE");
                break;
            case "branch with one branch": Segments(Branch(parallel: true)).Elements("o").Last().Remove(); break;
            case "empty branch":
                var list = Segments(Branch(parallel: true)).Elements("o").Last().Elements("o").First().Elements("l2").First();
                list.RemoveNodes();
                list.Attribute("cet")?.Remove();
                break;
            case "empty transition condition": Sfc.SetAttribute(Transition("bC"), SfcAttributeIds.Name, " "); break;
            case "unknown qualifier": Sfc.SetAttribute(Sfc.Objects(r, "SFCActionAssociation").Single(), SfcAttributeIds.Qualifier, "Q"); break;
            case "timed qualifier without time": Sfc.SetAttribute(Sfc.Objects(r, "SFCActionAssociation").Single(), SfcAttributeIds.Qualifier, "L"); break;
            case "empty action name": Sfc.SetAttribute(Sfc.Objects(r, "SFCActionAssociation").Single(), SfcAttributeIds.Name, ""); break;
            case "unknown field": Step("StepA").AddFirst(new XElement("v", new XAttribute("n", "Extra"), "1")); break;
            case "missing field": Step("StepA").Elements().First(e => (string?)e.Attribute("n") == "EmbeddedExitAction").Remove(); break;
            case "unquoted value": Sfc.AttributeValue(Step("StepA"), SfcAttributeIds.Name).Value = "StepA"; break;
            case "bool value": Sfc.SetAttribute(Step("StepA"), SfcAttributeIds.Exclude, "YES"); break;
            case "duplicate attribute":
                var attributes = Step("StepA").Elements("l2").First(l => (string?)l.Attribute("n") == "Attributes");
                var copy = new XElement(attributes.Elements("o").First());
                copy.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = "5000L";
                attributes.Add(copy);
                break;
            case "duplicate id": Step("StepA").Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = Sfc.FieldValue(Step("StepB"), "Id")!; break;
            case "wrong IdParent": Step("StepA").Elements("v").First(v => (string?)v.Attribute("n") == "IdParent").Value = "4L"; break;
            case "list typing": Sfc.Objects(r, "SFCActionAssociation").Single().SetAttributeValue("t", "SFCActionAssociation"); break;
            case "duplicate type in TypeList":
                var types = r.Element("XmlArchive")!.Element("TypeList")!;
                types.Add(new XElement(types.Elements("Type").First(t => (string?)t.Attribute("n") == "SFCStep")));
                break;
            case "unknown element kind": Step("StepC").SetAttributeValue("t", "SFCMacroStep"); break;
            case "step in a branch list":
                var segments = Segments(Branch(parallel: true));
                var stray = new XElement(Step("StepC"));
                stray.SetAttributeValue("t", "SFCStep");
                stray.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = "6000L";
                foreach (var (a, i) in stray.Descendants("o").Where(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "AttributeId")).Select((a, i) => (a, i)))
                    a.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = $"{6001 + i}L";
                foreach (var o in segments.Elements("o"))
                    o.SetAttributeValue("t", "SFCSegment");
                segments.Attribute("cet")?.Remove();
                segments.Add(stray);
                break;
            default: throw new ArgumentException(mutation);
        }
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_missing_type_or_wrong_guid_is_repaired_not_refused(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var broken = BodyEdit.Apply(body, r =>
        {
            var types = r.Element("XmlArchive")!.Element("TypeList")!;
            types.Elements("Type").First(t => (string?)t.Attribute("n") == "SFCJump").Remove();
            types.Elements("Type").First(t => (string?)t.Attribute("n") == "SFCBranch").Value = "{00000000-0000-0000-0000-000000000000}";
        });
        var check = GraphicalWriteGuard.Check(body, broken);
        Assert.True(check.Refusal is null, check.Refusal);
        Assert.Contains(check.Repairs, r => r.Contains("SFCJump"));
        Assert.Contains(check.Repairs, r => r.Contains("SFCBranch"));
        Assert.Empty(SfcValidator.Validate(check.Body));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void The_removal_guard_counts_steps_transitions_branches_and_actions(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        // Drop the parallel branch and the transition after it (StepC, bB, jump stays valid), and the action association.
        var cut = BodyEdit.Apply(body, r =>
        {
            var root = r.Descendants("o").First(o => (string?)o.Attribute("n") == "Root").Elements("o").First().Elements("l2").First().Elements("o").ToList();
            Assert.Equal("SFCBranch", Sfc.TypeOf(root[4]));
            root[4].Remove();
            root[5].Remove();
            var association = Sfc.Objects(r, "SFCActionAssociation").Single();
            var list = association.Parent!;
            association.Remove();
            list.RemoveNodes();
            list.Attribute("cet")?.Remove();
        });
        var check = GraphicalWriteGuard.Check(body, cut);
        Assert.NotNull(check.Refusal);
        Assert.Equal(5, check.RemovalCount); // 2 steps, 1 transition, 1 branch, 1 action association
        Assert.Contains(check.Removals, r => r.Contains("StepD") && r.Contains("StepE"));
        Assert.Contains(check.Removals, r => r.Contains("action associations"));
        // Confirming the count is not enough: no probe showed XAE builds a chart whose branch was removed this way.
        var confirmed = GraphicalWriteGuard.Check(body, cut, allowRemoval: 5);
        Assert.NotNull(confirmed.Refusal);
        Assert.Contains("Removing a branch is not proven", confirmed.Refusal);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_removed_action_association_passes_once_the_count_is_confirmed(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var cut = BodyEdit.Apply(body, r =>
        {
            var association = Sfc.Objects(r, "SFCActionAssociation").Single();
            var list = association.Parent!;
            association.Remove();
            list.RemoveNodes();
            list.Attribute("cet")?.Remove();
        });
        Assert.NotNull(GraphicalWriteGuard.Check(body, cut).Refusal);
        Assert.Null(GraphicalWriteGuard.Check(body, cut, allowRemoval: 1).Refusal);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_step_moved_into_an_existing_branch_is_refused_as_unproven(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var moved = BodyEdit.Apply(body, r =>
        {
            var root = r.Descendants("o").First(o => (string?)o.Attribute("n") == "Root").Elements("o").First().Elements("l2").First().Elements("o").ToList();
            // The last step of the main sequence goes to the end of the first segment of an existing branch.
            var step = root.Last(o => Sfc.TypeOf(o) == "SFCStep");
            var segment = Sfc.Objects(r, "SFCSegment").First(s => s.Ancestors("o").Any(a => Sfc.TypeOf(a) == "SFCBranch"));
            var target = segment.Descendants("l2").First();
            step.Remove();
            target.Add(step);
        });
        var unproven = SfcValidator.UnprovenChanges(GraphicalXml.Parse(body), GraphicalXml.Parse(moved));
        Assert.Contains(unproven, v => v.Rule == "unproven-change" && v.Message.Contains("moved from") && v.Message.Contains("sfc_add_branch"));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_violation_the_stored_body_has_does_not_block_another_edit(string build)
    {
        var stored = BodyEdit.Apply(Sfc.Fixture(build, "sfc-all-constructs"), r => Sfc.SetAttribute(Sfc.Named(r, "SFCStep", "StepC"), SfcAttributeIds.InitStep, "TRUE"));
        var edited = BodyEdit.Apply(stored, r => Sfc.SetAttribute(Sfc.Named(r, "SFCStep", "StepA"), SfcAttributeIds.Name, "StepA2"));
        var check = SfcValidator.Check(stored, edited);
        Assert.Empty(check.Refused);
        Assert.Contains(check.Existing, v => v.Rule == "initial-step");

        // A second fault of the same kind is new.
        var worse = BodyEdit.Apply(stored, r => Sfc.SetAttribute(Sfc.Named(r, "SFCStep", "StepA"), SfcAttributeIds.Name, "StepB"));
        Assert.Contains(SfcValidator.Check(stored, worse).Refused, v => v.Rule == "step-name");
    }

    [Fact]
    public void The_write_mode_switch_reads_its_setting()
    {
        Assert.Equal(SfcWriteMode.AttributeValuesOnly, SfcWriteRule.ParseMode("attribute-values"));
        Assert.Equal(SfcWriteMode.AttributeValuesOnly, SfcWriteRule.ParseMode("AttributeValuesOnly"));
        Assert.Equal(SfcWriteMode.Validated, SfcWriteRule.ParseMode(null));
        Assert.Equal(SfcWriteMode.Validated, SfcWriteRule.ParseMode("validated"));
    }
}

/// <summary>The SFC operations of the hardening plan (section 6): before and after outline, and the validator passes.</summary>
public sealed class SfcEditorTests
{
    private static SfcEditResult Apply(string body, params SfcOperation[] operations) => Apply(body, null, operations);

    private static SfcEditResult Apply(string body, SfcCodeContext? code, params SfcOperation[] operations)
    {
        var result = SfcEditor.Apply(body, operations, code);
        Assert.Empty(SfcValidator.Validate(result.Body).Where(v => v.Action == GraphicalRuleAction.Enforce));
        var check = GraphicalWriteGuard.Check(body, result.Body, allowRemoval: result.RemovalCount == 0 ? null : result.RemovalCount);
        Assert.True(check.Refusal is null, check.Refusal);
        Assert.Empty(check.Repairs);
        Assert.Equal(0, GraphicalCodeRenderer.RenderView(result.Body)!.NotRenderedCount);
        return result;
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Rename_step_updates_jumps_and_reports_references(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var code = new SfcCodeContext([("Action ActRun", "IF Init.x AND Init.t > T#1S THEN\n  bOut1 := TRUE;\nEND_IF"), ("declaration", "VAR bInit : BOOL; END_VAR")]);
        var result = Apply(body, code, new SfcOperation("sfc_rename_step", Step: "Init", NewName: "Start"));
        Assert.Equal(["INITIAL_STEP Start", "  TRANSITION bA", "STEP Run", "  TRANSITION bB", "  JUMP Start"], Sfc.Outline(result.Body));
        Assert.Equal(["Action ActRun, line 1: Init.x, Init.t"], result.References);
        Assert.Contains(result.Notes, n => n.Contains("1 jump(s)"));

        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_rename_step", Step: "Init", NewName: "Run")]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_rename_step", Step: "Init", NewName: "2nd")]));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Delete_step_needs_confirmation_and_takes_its_transition(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var refused = Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_delete_step", Step: "Run")]));
        Assert.Contains("confirmRemovals", refused.Message);
        Assert.Contains("transition bB", refused.Message);

        var result = Apply(body, new SfcOperation("sfc_delete_step", Step: "Run", ConfirmRemovals: true));
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bA", "  JUMP Init"], Sfc.Outline(result.Body));
        Assert.Equal(2, result.RemovalCount);
        Assert.NotNull(GraphicalWriteGuard.Check(body, result.Body).Refusal);

        Assert.Contains("initial step", Assert.Throws<ArgumentException>(() =>
            SfcEditor.Apply(body, [new SfcOperation("sfc_delete_step", Step: "Init", ConfirmRemovals: true)])).Message);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Delete_step_in_a_branch_lists_its_actions(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var withAction = Apply(body, new SfcOperation("sfc_set_action_association", Step: "StepA", Action: "ActRun", Qualifier: "S")).Body;
        withAction = BodyEdit.Apply(withAction, r => Sfc.SetAttribute(Sfc.Named(r, "SFCStep", "StepA"), SfcAttributeIds.ExitAction, "ActOut"));
        var refused = Assert.Throws<ArgumentException>(() => SfcEditor.Apply(withAction, [new SfcOperation("sfc_delete_step", Step: "StepA")]));
        Assert.Contains("action association S ActRun", refused.Message);
        Assert.Contains("ActOut", refused.Message);

        var result = Apply(withAction, new SfcOperation("sfc_delete_step", Step: "StepA", ConfirmRemovals: true));
        Assert.Equal(3, result.RemovalCount);
        var lines = Sfc.Outline(result.Body);
        Assert.Equal(["ALTERNATIVE_BRANCH {", "  branch 1:", "      TRANSITION bB", "  branch 2:"], lines[2..6]);
        Assert.DoesNotContain(lines, l => l.Contains("StepA"));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Add_step_transition_after_a_step_or_a_transition(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var afterStep = Apply(body, new SfcOperation("sfc_add_step_transition", Step: "Run", NewName: "Fill", Condition: "bFull AND NOT bC"));
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bA", "STEP Run", "  TRANSITION bFull AND NOT bC", "STEP Fill", "  TRANSITION bB", "  JUMP Init"],
            Sfc.Outline(afterStep.Body));

        var bA = SfcEditor.ListElements(body).First(e => e.Kind == "Transition" && e.Name == "bA").Id;
        var afterTransition = Apply(body, new SfcOperation("sfc_add_step_transition", ElementId: bA, NewName: "Fill", Condition: "bD"));
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bA", "STEP Fill", "  TRANSITION bD", "STEP Run", "  TRANSITION bB", "  JUMP Init"],
            Sfc.Outline(afterTransition.Body));

        // New Ids above every stored one; the step has all its attributes, as XAE writes them.
        var maxBefore = GraphicalXml.Parse(body).Descendants("v").Where(v => (string?)v.Attribute("n") == "Id" && v.Value.EndsWith('L'))
            .Max(v => long.Parse(v.Value.TrimEnd('L')));
        var fill = SfcDocument.Parse(afterTransition.Body).FindStep("Fill")!;
        Assert.True(fill.IdNumber > maxBefore);
        Assert.Equal(11, fill.Attributes.Count);
        Assert.All(fill.Attributes, a => Assert.Equal(fill.Id, Sfc.FieldValue(a.Element, "IdParent")));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Set_transition_changes_the_condition(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var result = Apply(body, new SfcOperation("sfc_set_transition", Step: "Init", Condition: "bA AND fbT.Q"));
        Assert.Equal("  TRANSITION bA AND fbT.Q", Sfc.Outline(result.Body)[1]);
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_set_transition", Step: "Init", Condition: "  ")]));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Set_transition_keeps_the_variable_name_of_a_new_chart(string build)
    {
        // A chart XAE creates stores the transition's variable name ("Init__to__Init"); the condition is still the Name.
        var body = BodyEdit.Apply(Sfc.Fixture(build, "sfc-step-transition-jump"), r =>
            Sfc.Named(r, "SFCTransition", "bA").Elements("n").First(n => (string?)n.Attribute("n") == "VariableName")
                .ReplaceWith(XElement.Parse("""<v n="VariableName">"Init__to__Run"</v>""")));
        var result = Apply(body, new SfcOperation("sfc_set_transition", Step: "Init", Condition: "bC"));
        Assert.Equal("  TRANSITION bC", Sfc.Outline(result.Body)[1]);
        Assert.Contains("""<v n="VariableName">"Init__to__Run"</v>""", result.Body);

        // An embedded transition body still holds the condition: refused.
        var embedded = BodyEdit.Apply(body, r =>
            Sfc.Named(r, "SFCTransition", "bA").Elements("n").First(n => (string?)n.Attribute("n") == "EmbeddedTransition")
                .ReplaceWith(XElement.Parse("""<o n="EmbeddedTransition" t="EmbeddedBody"><v n="Text">"bA"</v></o>""")));
        var refused = Assert.Throws<ArgumentException>(() => SfcEditor.Apply(embedded, [new SfcOperation("sfc_set_transition", Step: "Init", Condition: "bC")]));
        Assert.Contains("EmbeddedTransition", refused.Message);
        Assert.DoesNotContain("VariableName", refused.Message);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Add_alternative_branch_makes_the_next_transition_its_first_branch(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var result = Apply(body, new SfcOperation("sfc_add_branch", Step: "Run", Kind: "alternative", Branches: ["bC", "bD"]));
        Assert.Equal(
            [
                "INITIAL_STEP Init", "  TRANSITION bA", "STEP Run", "ALTERNATIVE_BRANCH {", "  branch 1:", "      TRANSITION bB", "  branch 2:", "      TRANSITION bC",
                "  branch 3:", "      TRANSITION bD", "}", "  JUMP Init",
            ], Sfc.Outline(result.Body));
        // The TypeList gains SFCBranch, which the fixture did not need.
        Assert.Contains("SFCBranch", SfcValidator.RequiredTypes(GraphicalXml.Parse(result.Body).Element("XmlArchive")!.Element("Data")!.Element("o")!));
        Assert.Contains(result.Notes, n => n.Contains("TypeList: added type 'SFCBranch'"));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Add_parallel_branch_makes_the_next_step_its_first_branch(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var result = Apply(body, new SfcOperation("sfc_add_branch", Step: "Init", Kind: "parallel", Branches: ["Heat"]));
        Assert.Equal(
            ["INITIAL_STEP Init", "  TRANSITION bA", "PARALLEL_BRANCH {", "  branch 1:", "    STEP Run", "  branch 2:", "    STEP Heat", "}", "  TRANSITION bB", "  JUMP Init"],
            Sfc.Outline(result.Body));
        var run = SfcDocument.Parse(result.Body).FindStep("Run")!;
        Assert.Equal(run.Segment!.Id, run.IdParent);

        // One branch is not a branch; a parallel branch goes after a transition.
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(Sfc.Fixture(build, "sfc-all-constructs"),
            [new SfcOperation("sfc_add_branch", Step: "StepC", Kind: "parallel", Branches: ["Heat"])]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body,
            [new SfcOperation("sfc_add_branch", ElementId: SfcDocument.Parse(body).FindStep("Run")!.Id, Kind: "alternative", Branches: [])]));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Add_jump_ends_a_branch(string build)
    {
        var body = Sfc.Fixture(build, "sfc-alternative-branch");
        var bD = SfcEditor.ListElements(body).First(e => e.Name == "bD").Id;
        var result = Apply(body, new SfcOperation("sfc_add_jump", ElementId: bD, Target: "stepa"));
        var lines = Sfc.Outline(result.Body);
        Assert.Equal(["      TRANSITION bD", "      JUMP StepA", "}", "  JUMP Init"], lines[^4..]);

        var bA = SfcEditor.ListElements(body).First(e => e.Name == "bA").Id;
        Assert.Contains("end of a sequence", Assert.Throws<ArgumentException>(() =>
            SfcEditor.Apply(body, [new SfcOperation("sfc_add_jump", ElementId: bA, Target: "Init")])).Message);
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_add_jump", ElementId: bD, Target: "Nowhere")]));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Set_action_association_adds_changes_and_removes(string build)
    {
        var body = Sfc.Fixture(build, "sfc-action-association");
        var changed = Apply(body, new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActRun", Qualifier: "s"));
        Assert.Equal("    ACTION S ActRun", Sfc.Outline(changed.Body)[1]);

        var added = Apply(body, new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActLamp", Qualifier: "L", Time: "T#5S"));
        Assert.Equal(["INITIAL_STEP Init", "    ACTION N ActRun", "    ACTION L T#5S ActLamp"], Sfc.Outline(added.Body)[..3]);
        Assert.Contains(added.Notes, n => n.Contains("not yet from a body XAE wrote"));

        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActLamp", Qualifier: "D")]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActLamp", Qualifier: "X")]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActRun", Remove: true)]));
        var removed = Apply(body, new SfcOperation("sfc_set_action_association", Step: "Init", Action: "ActRun", Remove: true, ConfirmRemovals: true));
        Assert.Equal(1, removed.RemovalCount);
        Assert.Equal(["INITIAL_STEP Init", "  TRANSITION bA", "  JUMP Init"], Sfc.Outline(removed.Body));

        // A chart without associations gains the type in its TypeList.
        var first = Apply(Sfc.Fixture(build, "sfc-step-transition-jump"), new SfcOperation("sfc_set_action_association", Step: "Run", Action: "ActRun"));
        Assert.Equal("    ACTION N ActRun", Sfc.Outline(first.Body)[3]);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Set_initial_step_moves_the_flag(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var result = Apply(body, new SfcOperation("sfc_set_initial_step", Step: "Run"));
        var lines = Sfc.Outline(result.Body);
        Assert.Equal("STEP Init", lines[0]);
        Assert.Equal("INITIAL_STEP Run", lines[2]);
        Assert.Single(SfcDocument.Parse(result.Body).Steps, s => s.IsInitial);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Several_operations_build_a_chart_that_passes_the_validator(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var result = Apply(body,
            new SfcOperation("sfc_add_step_transition", Step: "Run", NewName: "Fill", Condition: "bC"),
            new SfcOperation("sfc_add_branch", Step: "Fill", Kind: "alternative", Branches: ["bD"]),
            new SfcOperation("sfc_add_step_transition", ElementId: "", Step: "Run", NewName: "Wait", Condition: "fbT.Q"),
            new SfcOperation("sfc_set_action_association", Step: "Fill", Action: "ActRun", Qualifier: "N"),
            new SfcOperation("sfc_rename_step", Step: "Fill", NewName: "Filling"));
        Assert.Equal(
            [
                "INITIAL_STEP Init", "  TRANSITION bA", "STEP Run", "  TRANSITION fbT.Q", "STEP Wait", "  TRANSITION bC", "STEP Filling", "    ACTION N ActRun",
                "ALTERNATIVE_BRANCH {", "  branch 1:", "      TRANSITION bB", "  branch 2:", "      TRANSITION bD", "}", "  JUMP Init",
            ], Sfc.Outline(result.Body));
        var ids = GraphicalXml.Parse(result.Body).Descendants("v").Where(v => (string?)v.Attribute("n") == "Id" && v.Value.EndsWith('L')).Select(v => v.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Operations_are_checked_before_anything_is_read()
    {
        Assert.Throws<ArgumentException>(() => SfcEditor.Normalize([]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Normalize([new SfcOperation("sfc_bogus", Step: "A")]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Normalize([new SfcOperation("sfc_rename_step", NewName: "B")]));
        Assert.Throws<ArgumentException>(() => SfcEditor.Normalize([new SfcOperation("sfc_add_branch", Step: "A", Kind: "diagonal", Branches: ["x"])]));
        Assert.Equal("sfc_rename_step", SfcEditor.Normalize([new SfcOperation("rename_step", Step: "A", NewName: "B")])[0].Operation);
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply("<NWL />", [new SfcOperation("sfc_rename_step", Step: "A", NewName: "B")]));
    }
}

/// <summary>
/// Whole-body SFC writes: what the chart rules cannot see is still refused or counted (embedded bodies, the order of
/// elements, moves that are not the one sfc_add_branch makes, a step removed in one place and added in another).
/// </summary>
public sealed class SfcWholeBodyWriteTests
{
    /// <summary>The fixture with an embedded ST main action on step Run.</summary>
    private static string WithEmbeddedBody(string build) => BodyEdit.Apply(Sfc.Fixture(build, "sfc-step-transition-jump"), r =>
    {
        var run = Sfc.Named(r, "SFCStep", "Run");
        run.Elements("n").First(n => (string?)n.Attribute("n") == "EmbeddedMainAction")
            .ReplaceWith(XElement.Parse("""<o n="EmbeddedMainAction" t="EmbeddedBody"><v n="Text">"bOut1 := TRUE;"</v></o>"""));
    });

    private static List<XElement> RootItems(XElement root)
        => root.Descendants("o").First(o => (string?)o.Attribute("n") == "Root").Elements("o").First().Elements("l2").First().Elements("o").ToList();

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_dropped_embedded_body_is_refused_and_counted(string build)
    {
        var stored = WithEmbeddedBody(build);
        var check = GraphicalWriteGuard.Check(stored, Sfc.Fixture(build, "sfc-step-transition-jump"));
        Assert.NotNull(check.Refusal);
        Assert.Contains("EmbeddedMainAction", check.Refusal);
        Assert.Equal(1, check.RemovalCount);
        // A changed embedded body is refused too.
        var changed = BodyEdit.Apply(stored, r => r.Descendants("v").Single(v => v.Value == "\"bOut1 := TRUE;\"").Value = "\"bOut1 := FALSE;\"");
        Assert.Contains("changes", GraphicalWriteGuard.Check(stored, changed).Refusal);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Deleting_a_step_counts_its_embedded_body(string build)
    {
        var stored = WithEmbeddedBody(build);
        var result = SfcEditor.Apply(stored, [new SfcOperation("sfc_delete_step", Step: "Run", ConfirmRemovals: true)]);
        Assert.Equal(3, result.RemovalCount);
        Assert.Equal(result.RemovalCount, result.Removals.Count);
        Assert.Null(GraphicalWriteGuard.Check(stored, result.Body, allowRemoval: result.RemovalCount).Refusal);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Swapped_steps_are_refused(string build)
    {
        var body = Sfc.Fixture(build, "sfc-all-constructs");
        var swapped = BodyEdit.Apply(body, r =>
        {
            var init = Sfc.Named(r, "SFCStep", "Init");
            var c = Sfc.Named(r, "SFCStep", "StepC");
            var initCopy = new XElement(init);
            var cCopy = new XElement(c);
            init.ReplaceWith(cCopy);
            c.ReplaceWith(initCopy);
        });
        var check = GraphicalWriteGuard.Check(body, swapped);
        Assert.NotNull(check.Refusal);
        Assert.Contains("change their order", check.Refusal);
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void Only_the_move_of_sfc_add_branch_passes(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var added = SfcEditor.Apply(body, [new SfcOperation("sfc_add_branch", Step: "Run", Kind: "alternative", Branches: ["bD"])]);
        Assert.Null(GraphicalWriteGuard.Check(body, added.Body).Refusal);

        // The initial step moved into the new branch as well.
        var two = BodyEdit.Apply(added.Body, r =>
        {
            var init = Sfc.Named(r, "SFCStep", "Init");
            var segment = Sfc.Objects(Sfc.Branch(r, parallel: false), "SFCSegment").First();
            var first = segment.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList");
            init.Remove();
            first.AddFirst(init);
        });
        Assert.Contains(SfcValidator.UnprovenChanges(GraphicalXml.Parse(body), GraphicalXml.Parse(two)), v => v.Message.Contains("moved from"));

        // The new branch, with the moved transition, placed somewhere else in the sequence.
        var elsewhere = BodyEdit.Apply(added.Body, r =>
        {
            var branch = Sfc.Branch(r, parallel: false);
            var items = RootItems(r);
            branch.Remove();
            items[0].AddAfterSelf(branch);
        });
        Assert.Contains(SfcValidator.UnprovenChanges(GraphicalXml.Parse(body), GraphicalXml.Parse(elsewhere)), v => v.Message.Contains("moved from"));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void AllowRemoval_confirms_the_removals_of_a_call_and_pins_the_count(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var delete = new SfcOperation("sfc_delete_step", Step: "Run");
        Assert.Contains("allowRemoval", Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [delete])).Message);
        Assert.Equal(2, SfcEditor.Apply(body, [delete], allowRemoval: 2).RemovalCount);
        Assert.Contains("allowRemoval=2", Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [delete], allowRemoval: 1)).Message);
        Assert.Throws<ArgumentException>(() => SfcEditor.Apply(body, [delete with { ConfirmRemovals = true }], allowRemoval: 3));
    }

    [Theory]
    [MemberData(nameof(Sfc.Builds), MemberType = typeof(Sfc))]
    public void A_step_removed_in_one_place_and_added_in_another_counts_as_a_removal(string build)
    {
        var body = Sfc.Fixture(build, "sfc-step-transition-jump");
        var added = SfcEditor.Apply(body, [new SfcOperation("sfc_add_step_transition", Step: "Run", NewName: "Extra", Condition: "bX")]);
        var replaced = SfcEditor.Apply(added.Body, [new SfcOperation("sfc_delete_step", Step: "Run", ConfirmRemovals: true)]);
        // Run goes with the new transition after it; the stored chart still has as many steps and transitions.
        var check = GraphicalWriteGuard.Check(body, replaced.Body);
        Assert.Equal(1, check.RemovalCount);
        Assert.Contains(check.Removals, r => r.Contains("Run"));
        Assert.Null(GraphicalWriteGuard.Check(body, replaced.Body, allowRemoval: 1).Refusal);
    }
}
