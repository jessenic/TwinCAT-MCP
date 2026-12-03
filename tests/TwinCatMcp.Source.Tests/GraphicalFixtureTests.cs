using System.Xml.Linq;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// Bodies captured from XAE by GraphicalProbeE2eTests (Fixtures/Graphical/&lt;build&gt;, see docs/GRAPHICAL_PROBES.md).
/// They hold only names the probes chose. These tests pin what the probes found about the stored shapes.
/// </summary>
public sealed class GraphicalFixtureTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");

    public static IEnumerable<object[]> Bodies() =>
        Directory.GetFiles(Folder, "*.xml", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".plcopen.xml", StringComparison.OrdinalIgnoreCase))
            .Select(f => new object[] { Path.GetRelativePath(Folder, f) });

    private static string Body(string relative) => File.ReadAllText(Path.Combine(Folder, relative));

    [Theory]
    [MemberData(nameof(Bodies))]
    public void Every_captured_body_is_well_formed_and_renders(string relative)
    {
        var body = Body(relative);
        var root = GraphicalXml.Parse(body);
        Assert.Contains(root.Name.LocalName, new[] { "NWL", "CFC", "SFC" });
        Assert.NotNull(root.Element("XmlArchive")?.Element("TypeList"));
        Assert.NotNull(GraphicalCodeRenderer.Render(body));
        Assert.True(GraphicalXml.SameModel(body, GraphicalXml.Minify(body)));
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void Every_type_used_is_listed_in_the_type_list(string relative)
    {
        var root = GraphicalXml.Parse(Body(relative));
        var listed = root.Element("XmlArchive")!.Element("TypeList")!.Elements("Type").Select(t => (string)t.Attribute("n")!).ToHashSet();
        var used = root.Element("XmlArchive")!.Element("Data")!.Descendants()
            .SelectMany(e => new[] { (string?)e.Attribute("t"), (string?)e.Attribute("cet") })
            .OfType<string>().Distinct();
        Assert.All(used, type => Assert.Contains(type, listed));
    }

    /// <summary>
    /// A jump and a return in FBD are BoxTreeAssign targets with flag 4 (the operand is the label) and flag 8; the
    /// label is the Label field of the target network.
    /// </summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void Fbd_jump_and_return_are_coil_flags_4_and_8(string build)
    {
        var path = Path.Combine(build, "fbd-jump-label-return-eneno.xml");
        if (!File.Exists(Path.Combine(Folder, path)))
            return;
        var root = GraphicalXml.Parse(Body(path));
        var targets = root.Descendants("o").Where(o => Field(o, "LValue") is not null && Field(o, "Operand") is { Name.LocalName: "v" } && o.Parent is { } p && (string?)p.Attribute("n") == "OutputItems" && p.Parent?.Parent?.Name == "o"
                                                       && p.Parent!.Parent!.Elements().Any(e => (string?)e.Attribute("n") == "RValue"))
            .Select(o => (Name: Field(o, "Operand")!.Value, Flags: Field(Field(o, "Flags")!, "Flags")!.Value)).ToList();
        Assert.Contains(("\"lblSkip\"", "4"), targets);
        Assert.Contains(targets, t => t.Flags == "8");
        Assert.Contains(root.Descendants("v"), v => (string?)v.Attribute("n") == "Label" && v.Value == "\"lblSkip\"");
    }

    public static IEnumerable<object[]> Builds() =>
        Directory.GetDirectories(Folder).Select(d => new object[] { Path.GetFileName(d) });

    private static XElement? Field(XElement parent, string name) => parent.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == name);
}
