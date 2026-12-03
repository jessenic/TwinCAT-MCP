using System.Diagnostics;
using System.Xml.Linq;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The CFC model on the composer and selector bodies XAE stored (both builds): their list pins, the operations on them,
/// the execution order by data flow, the view of long chains, the layout of new elements and the output pin shape of a
/// body that does not show its build.
/// </summary>
public sealed class CfcComposerSelectorTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    private static string Fixture(string build, string name) => File.ReadAllText(Path.Combine(Folder, build, name + ".xml"));

    private static string? Type(XElement o) => (string?)o.Attribute("t") ?? (o.Parent is { Name.LocalName: "l2" } l ? (string?)l.Attribute("cet") : null);

    private static XElement? V(XElement o, string n) => o.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == n);

    public static TheoryData<string, string> Bodies() => new()
    {
        { "3.1.4026.27", "cfc-composer" }, { "3.1.4026.27", "cfc-selector" },
        { "3.1.4024.78", "cfc-composer" }, { "3.1.4024.78", "cfc-selector" },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public void The_model_reads_the_list_pins_of_composers_and_selectors(string build, string name)
    {
        var body = Fixture(build, name);
        var doc = CfcDocument.Parse(body);
        Assert.DoesNotContain(doc.Connections, doc.Dangles);

        var element = doc.Elements.Single(e => e.Kind is CfcElementKind.Composer or CfcElementKind.Selector);
        if (element.Kind == CfcElementKind.Composer)
        {
            Assert.Equal("ST_Pair", element.Text);
            Assert.Equal(["a", "b"], element.Inputs.Select(p => p.Name));
            Assert.Single(element.Outputs);
        }
        else
        {
            Assert.Single(element.Inputs);
            Assert.Equal(["a", "b"], element.Outputs.Select(p => p.Name));
        }

        var list = CfcEditor.ListElements(body);
        Assert.DoesNotContain(list.SelectMany(e => e.Pins), p => p.Contains("missing pin", StringComparison.Ordinal));
        var info = list.Single(e => e.Id == element.Id);
        Assert.Equal(element.Kind.ToString().ToLowerInvariant(), info.Kind);
        Assert.Equal(3, info.Pins.Count);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void Clean_keeps_the_connections_of_composers_and_selectors(string build, string name)
    {
        var body = Fixture(build, name);
        var result = CfcEditor.Apply(body, [new CfcElementOperation("cfc_clean", Confirm: true)]);
        Assert.Empty(result.Removed);
        Assert.Equal(0, result.RemovalCount);
        Assert.Equal(GraphicalCodeRenderer.Render(body), GraphicalCodeRenderer.Render(result.Body));
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void Deleting_a_composer_or_selector_removes_it_with_its_connections(string build, string name)
    {
        var body = Fixture(build, name);
        var element = CfcDocument.Parse(body).Elements.Single(e => e.Kind is CfcElementKind.Composer or CfcElementKind.Selector);
        var result = CfcEditor.Apply(body, [new CfcElementOperation("cfc_delete_element", ElementId: element.Id.ToString())]);
        var after = CfcDocument.Parse(result.Body);
        Assert.Null(after.Find(element.Id));
        Assert.DoesNotContain(after.Connections, after.Dangles);
        // The element and its three connections.
        Assert.Equal(4, result.RemovalCount);
        Assert.Equal(4, result.Removed.Count);
        Assert.DoesNotContain(result.Removed, r => r.Contains("(no pin)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_composer_input_takes_a_new_input_by_member_name()
    {
        var body = Fixture("3.1.4026.27", "cfc-composer");
        var composer = CfcDocument.Parse(body).Elements.Single(e => e.Kind == CfcElementKind.Composer);
        var result = CfcEditor.Apply(body,
        [
            new CfcElementOperation("cfc_disconnect", DestElementId: composer.Id.ToString(), DestPin: "b"),
            new CfcElementOperation("cfc_add_input", Text: "nOther", DestElementId: composer.Id.ToString(), DestPin: "b"),
        ]);
        Assert.Contains("stOut := ST_Pair(a := bA, b := nOther);", GraphicalCodeRenderer.Render(result.Body));
    }

    [Fact]
    public void Execution_order_by_data_flow_sees_selector_outputs()
    {
        // The selector last in the list: the outputs it feeds run before it and read the previous cycle.
        var body = BodyEdit.Apply(Fixture("3.1.4026.27", "cfc-selector"), root =>
        {
            var selector = root.Descendants("o").First(o => (string?)o.Attribute("t") == "CFCSelectorElement");
            var list = selector.Parent!;
            selector.Remove();
            list.Add(selector);
        });
        var result = CfcEditor.Apply(body, [new CfcElementOperation("cfc_set_execution_order", ByDataFlow: true)]);
        Assert.DoesNotContain("already follows the data flow", string.Join("\n", result.Notes));
        var doc = CfcDocument.Parse(result.Body);
        var selector = doc.Elements.Single(e => e.Kind == CfcElementKind.Selector);
        Assert.All(doc.Elements.Where(e => e.Kind == CfcElementKind.Output), o => Assert.True(o.Order > selector.Order));
    }

    [Fact]
    public void An_in_out_pin_counts_as_a_source_and_a_destination()
    {
        var body = BodyEdit.Apply(Fixture("3.1.4026.27", "cfc-elements"), root =>
        {
            var box = root.Descendants("o").First(o => (string?)o.Attribute("t") == "CFCBoxElement");
            var pin = box.Elements("o").First(o => (string?)o.Attribute("n") == "Inputs").Element("l2")!.Elements("o").First();
            pin.SetAttributeValue("t", "CFCInOutPin");
        });
        var doc = CfcDocument.Parse(body);
        var pin = doc.Pins.Values.Single(p => p.IsInOut);
        Assert.True(pin.IsInput && pin.IsSource);
        var output = doc.Elements.First(e => e.Kind == CfcElementKind.Output).Inputs[0];
        Assert.False(doc.Dangles(new CfcConnection(new XElement("o"), 999, pin.Id, output.Id)));
        Assert.Contains(CfcEditor.ListElements(body).SelectMany(e => e.Pins), p => p.StartsWith("inout ", StringComparison.Ordinal));
    }

    /// <summary>composer -> selector (two outputs) -> composer (two inputs), repeated: each level used to double the work.</summary>
    private static string Chain(int levels)
    {
        var comp = XElement.Parse(Fixture("3.1.4026.27", "cfc-composer"));
        var sel = XElement.Parse(Fixture("3.1.4026.27", "cfc-selector"));
        var list = comp.Descendants("l2").First(l => (string?)l.Attribute("n") == "InnerList" && l.Parent!.Attribute("n")?.Value == "Items");
        var items = list.Elements("o").ToList();
        var composer = items.First(o => Type(o) == "CFCComposerElement");
        var output = items.First(o => Type(o) == "CFCOutputElement");
        var template = items.First(o => Type(o) == "CFCConnection");
        var selector = sel.Descendants("o").First(o => Type(o) == "CFCSelectorElement");
        long next = 1000;
        XElement Clone(XElement x)
        {
            var c = new XElement(x);
            foreach (var v in c.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id"))
                v.Value = next++ + "L";
            return c;
        }
        List<long> Pins(XElement e, params string[] types)
            => e.Descendants("o").Where(o => types.Contains(Type(o))).Select(o => long.Parse(V(o, "Id")!.Value.TrimEnd('L'))).ToList();
        void Connect(long source, long dest)
        {
            var c = Clone(template);
            V(c, "SourcePinId")!.Value = source + "L";
            V(c, "DestPinId")!.Value = dest + "L";
            list.Add(c);
        }
        var previous = Pins(composer, "CFCOutputPin")[0];
        list.Elements("o").Where(o => Type(o) == "CFCConnection" && V(o, "SourcePinId")!.Value == previous + "L").Remove();
        output.Remove();
        for (var i = 0; i < levels; i++)
        {
            var s = Clone(selector);
            list.Add(s);
            Connect(previous, Pins(s, "CFCInputPin", "CFCInputPinWithSetReset")[0]);
            var c = Clone(composer);
            list.Add(c);
            var outs = Pins(s, "CFCOutputPin");
            var ins = Pins(c, "CFCInputPin");
            Connect(outs[0], ins[0]);
            Connect(outs[1], ins[1]);
            previous = Pins(c, "CFCOutputPin")[0];
        }
        list.Add(output);
        Connect(previous, Pins(output, "CFCInputPinWithSetReset", "CFCInputPin")[0]);
        return comp.ToString(SaveOptions.DisableFormatting);
    }

    [Fact]
    public void The_view_of_a_composer_selector_chain_grows_linearly()
    {
        var small = GraphicalCodeRenderer.Render(Chain(10))!;
        var watch = Stopwatch.StartNew();
        var large = GraphicalCodeRenderer.Render(Chain(40))!;
        Assert.True(watch.ElapsedMilliseconds < 2000, $"{watch.ElapsedMilliseconds} ms");
        Assert.True(large.Length < small.Length * 6, $"{small.Length} -> {large.Length} characters");
        // A selector read twice is written once and named; its members are read from the name.
        Assert.Matches(@"_b\d+ := ST_Pair\(a := bA, b := nB\);", large);
        Assert.Matches(@"ST_Pair\(a := _b\d+\.a, b := _b\d+\.b\)", large);
    }

    [Theory]
    [InlineData("3.1.4026.27")]
    [InlineData("3.1.4024.78")]
    public void New_elements_keep_clear_of_existing_boxes(string build)
    {
        var body = Fixture(build, "cfc-elements");
        var result = CfcEditor.Apply(body,
        [
            new CfcElementOperation("cfc_add_box", BoxType: "AND"),
            new CfcElementOperation("cfc_add_input", Text: "bA", DestElementId: "@1", DestPin: "1"),
            new CfcElementOperation("cfc_add_input", Text: "bB", DestElementId: "@1", DestPin: "2"),
            new CfcElementOperation("cfc_add_output", Text: "bOut1", SourceElementId: "@1"),
            new CfcElementOperation("cfc_add_box", BoxType: "OR"),
        ]);
        var doc = CfcDocument.Parse(result.Body);
        static int Height(CfcElement b) => 3 + Math.Max(b.Inputs.Count, b.Outputs.Count);
        var boxes = doc.Elements.Where(e => e.Kind == CfcElementKind.Box).ToList();
        var newIds = result.NewElementIds.ToHashSet();
        foreach (var element in doc.Elements.Where(e => newIds.Contains(e.Id)))
        {
            var b = element.Bounds!.Value;
            foreach (var box in boxes.Where(x => x != element))
            {
                var r = box.Bounds!.Value;
                if (element.Kind == CfcElementKind.Box)
                    Assert.False(b.Y <= r.Y + Height(box) && r.Y <= b.Y + Height(element) && Math.Abs(b.X - r.X) < 12, $"{element.Describe()} at {b} meets {box.Describe()} at {r}");
                else
                    Assert.False(b.X > r.X && b.X < r.X + 12 && b.Y >= r.Y && b.Y < r.Y + Height(box), $"{element.Describe()} at {b} lies inside {box.Describe()} at {r}");
            }
        }
        // Inputs are stored where they touch the box (as in the corpus): at the box's x, on the pin's row.
        var and = doc.Elements.Single(e => e.Id == result.NewElementIds[0]).Bounds!.Value;
        var a = doc.Elements.Single(e => e.Id == result.NewElementIds[1]).Bounds!.Value;
        Assert.Equal((and.X, and.Y + 2), (a.X, a.Y));
    }

    [Theory]
    [InlineData("3.1.4026.27", "CFCInputPinWithSetReset", false)]
    [InlineData("3.1.4024.78", "CFCInputPin", true)]
    public void A_body_without_an_output_gets_the_output_pin_of_its_build(string build, string pinType, bool extensibleField)
    {
        // The selector body without its outputs; the 4026 body still shows its build by its implementation fields.
        var body = BodyEdit.Apply(Fixture(build, "cfc-selector"), root =>
        {
            var outputs = root.Descendants("o").Where(o => (string?)o.Attribute("t") == "CFCOutputElement").ToList();
            var pins = outputs.SelectMany(o => o.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id")).Select(v => v.Value).ToHashSet();
            root.Descendants("o").Where(o => (string?)o.Attribute("t") == "CFCConnection" &&
                                             o.Elements("v").Any(v => (string?)v.Attribute("n") == "DestPinId" && pins.Contains(v.Value))).Remove();
            outputs.Remove();
            if (build == "3.1.4024.78")
                root.Descendants("Type").Where(t => (string?)t.Attribute("n") == "CFCOutputElement").Remove();
            else
                root.Descendants("Type").Where(t => (string?)t.Attribute("n") is "CFCOutputElement" or "CFCInputPinWithSetReset").Remove();
        });
        var selector = CfcDocument.Parse(body).Elements.Single(e => e.Kind == CfcElementKind.Selector).Id.ToString();
        var result = CfcEditor.Apply(body, [new CfcElementOperation("cfc_add_output", Text: "bX", SourceElementId: selector, SourcePin: "a")]);
        var pin = GraphicalXml.Parse(result.Body).Descendants("o").Single(o => (string?)o.Attribute("t") == "CFCOutputElement").Elements("o").First();
        Assert.Equal(pinType, (string?)pin.Attribute("t"));
        Assert.Equal(extensibleField, pin.Elements("v").Any(v => (string?)v.Attribute("n") == "IsExtensiblePin"));

        var set = Record.Exception(() => CfcEditor.Apply(body, [new CfcElementOperation("cfc_add_output", Text: "bX", SourceElementId: selector, SourcePin: "a", SetReset: "set")]));
        if (extensibleField)
            Assert.Contains("CFCInputPinWithSetReset", Assert.IsType<ArgumentException>(set).Message);
        else
            Assert.Null(set);
    }
}
