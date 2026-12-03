using System.Xml.Linq;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// FBD/LD rules that depend on the TwinCAT build (docs/GRAPHICAL_PROBES.md, section 14), checked on the bodies XAE
/// stored on 3.1.4024.78 and 3.1.4026.27: a function block output with a null name, and a negated box input fed by
/// another box in LD.
/// </summary>
public sealed class NwlBuildRuleTests : IDisposable
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");
    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"twincat-mcp-builds-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    public static TheoryData<string> Builds() => new() { "3.1.4024.78", "3.1.4026.27" };

    private static string Fixture(string build, string name) => File.ReadAllText(Path.Combine(Folder, build, name + ".xml"));

    /// <summary>The body with the first unnamed ("") output operand of a box given a null name, the shape 3.1.4024 does not compile.</summary>
    internal static string WithNullName(string body)
    {
        var root = GraphicalXml.Parse(body);
        var operand = root.Descendants("l2").Where(l => (string?)l.Attribute("n") == "OutputItems" && l.Parent?.Parent is { } box &&
                                                        box.Elements().Any(e => (string?)e.Attribute("n") == "BoxType"))
            .SelectMany(l => l.Elements("o"))
            .Select(o => o.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Operand" && v.Value == "\"\""))
            .First(v => v is not null)!;
        operand.ReplaceWith(new XElement("n", new XAttribute("n", "Operand")));
        return GraphicalXml.Serialize(root);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_new_null_named_fb_output_is_refused_on_4024_and_unknown_builds_and_noted_on_4026(string fixtureBuild)
    {
        var stored = Fixture(fixtureBuild, "fbd-fb-output-empty-name");
        var edited = WithNullName(stored);

        var on4024 = GraphicalWriteGuard.Check(stored, edited, build: 4024).Refusal;
        Assert.Contains("null name", on4024);
        Assert.Contains("3.1.4024", on4024);
        Assert.Contains("<v n=\"Operand\">\"\"</v>", on4024);

        Assert.Contains("not known", GraphicalWriteGuard.Check(stored, edited).Refusal);

        var on4026 = GraphicalWriteGuard.Check(stored, edited, build: 4026);
        Assert.Null(on4026.Refusal);
        Assert.Contains(on4026.Warnings, w => w.Contains("null name") && w.Contains("3.1.4024"));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void An_empty_named_fb_output_is_accepted_on_every_build(string fixtureBuild)
    {
        var body = Fixture(fixtureBuild, "fbd-fb-output-empty-name");
        foreach (var build in new int?[] { 4024, 4026, null })
        {
            var check = GraphicalWriteGuard.Check(null, body, build: build);
            Assert.True(check.Refusal is null, check.Refusal);
            Assert.DoesNotContain(check.Warnings, w => w.Contains("null name"));
        }
    }

    [Fact]
    public void A_stored_null_name_stays_editable_on_4024_with_a_warning()
    {
        // The body XAE 3.1.4024.78 stored; that POU is out of the compile until the name is fixed.
        var stored = Fixture("3.1.4024.78", "fbd-fb-output-null-name");
        var network = NwlEditor.ListElements(stored).First().NetworkId!;
        var edit = NwlEditor.Apply(stored, NwlEditor.Normalize([new NwlElementOperation("set_network_title") { NetworkId = network, Text = "Timer" }]), null, 4024);
        var check = GraphicalWriteGuard.Check(stored, edit.Body, edit.Scope, build: 4024);
        Assert.True(check.Refusal is null, check.Refusal);
        Assert.Contains(check.Warnings, w => w.StartsWith("Already in the stored body") && w.Contains("null name"));

        // Copying the network introduces a second one: refused.
        var copy = NwlEditor.Apply(stored, NwlEditor.Normalize([new NwlElementOperation("duplicate_network") { NetworkId = network }]), null, 4024);
        Assert.Contains("null name", GraphicalWriteGuard.Check(stored, copy.Body, copy.Scope, build: 4024).Refusal);
    }

    /// <summary>
    /// set_pin_modifier on a box input fed by another box writes what XAE stored for that negation in LD on both
    /// builds (the feeding box's Flags), and both builds compile it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void Negating_a_box_fed_input_in_LD_writes_the_body_XAE_stores(string fixtureBuild)
    {
        var expected = Fixture(fixtureBuild, "ld-negated-box-input-feeder");
        var root = GraphicalXml.Parse(expected);
        var or = root.Descendants("o").Single(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "BoxType" && v.Value == "\"OR\""));
        or.Elements("o").Single(e => (string?)e.Attribute("n") == "Flags").Elements("v").Single(v => (string?)v.Attribute("n") == "Flags").Value = "0";
        var plain = GraphicalXml.Serialize(root);
        Assert.DoesNotContain("NOT", GraphicalCodeRenderer.Render(plain));

        var and = NwlEditor.ListElements(plain).Single(e => e.Kind == "box" && e.Name == "AND").Id;
        var build = TwinCatBuilds.Parse(fixtureBuild);
        var result = NwlEditor.Apply(plain, NwlEditor.Normalize([new NwlElementOperation("set_pin_modifier") { ElementId = and, Pin = 1, Modifier = "negated" }]), null, build);
        Assert.True(GraphicalXml.SameModel(expected, result.Body));
        Assert.Null(GraphicalWriteGuard.Check(plain, result.Body, result.Scope, build: build).Refusal);
        if (TwinCatBuilds.Is4026OrLater(build))
            Assert.DoesNotContain(result.Notes, n => n.Contains("export"));
        else
            Assert.Contains(result.Notes, n => n.Contains("3.1.4024 LD PLCopen export"));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void Both_negation_encodings_XAE_stored_in_LD_render_the_negation(string fixtureBuild)
    {
        foreach (var name in new[] { "ld-negated-box-input-feeder", "ld-negated-box-input-slot" })
            Assert.Contains("NOT", GraphicalCodeRenderer.Render(Fixture(fixtureBuild, name)));
    }

    [Fact]
    public void The_4024_LD_import_stores_no_negation()
    {
        // XAE 3.1.4024.78 imports PLCopen LD with a negated box-fed input, but the stored body has no negation.
        Assert.DoesNotContain("NOT", GraphicalCodeRenderer.Render(Fixture("3.1.4024.78", "ld-import-negated-box-input")));
    }

    [Fact]
    public void The_pinned_build_is_read_from_the_project_above_the_file()
    {
        var plc = Path.Combine(_temp, "Plc1", "POUs");
        Directory.CreateDirectory(plc);
        var pou = Path.Combine(plc, "PRG_A.TcPOU");
        File.WriteAllText(pou, "");
        Assert.Null(TwinCatBuilds.PinnedBuildFor(pou));

        var project = Path.Combine(_temp, "Scratch.tsproj");
        File.WriteAllText(project, "<?xml version=\"1.0\"?><TcSmProject TcSmVersion=\"1.0\" TcVersion=\"3.1.4024.78\"><Project /></TcSmProject>");
        Assert.Null(TwinCatBuilds.PinnedBuildFor(pou));
        File.WriteAllText(project, "<?xml version=\"1.0\"?><TcSmProject TcSmVersion=\"1.0\" TcVersion=\"3.1.4024.78\" TcVersionFixed=\"true\"><Project /></TcSmProject>");
        Assert.Equal(4024, TwinCatBuilds.PinnedBuildFor(pou));
        File.WriteAllText(project, "not xml");
        Assert.Null(TwinCatBuilds.PinnedBuildFor(pou));
    }
}
