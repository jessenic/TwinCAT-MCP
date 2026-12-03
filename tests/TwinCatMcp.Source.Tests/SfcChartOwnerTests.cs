namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The POU whose code an SFC rename or delete searches for step references: the owner of an action, not another
/// object with the action's name; and with one name in several PLC projects, the one the tree path names.
/// </summary>
public sealed class SfcChartOwnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"twincat-mcp-chart-owner-{Guid.NewGuid():N}");
    private readonly PlcProjectIndex _index;

    public SfcChartOwnerTests()
    {
        Write(@"PlcA\POUs\PRG_A.TcPOU", Pou("PRG_A", "{0a1b2c3d-0000-4000-8000-0000000000a1}", "IF Run.x THEN END_IF", ("ActRun", "{0a1b2c3d-0000-4000-8000-0000000000a2}")));
        Write(@"PlcA\POUs\ActRun.TcPOU", Pou("ActRun", "{0a1b2c3d-0000-4000-8000-0000000000a3}", "nOther := 1;"));
        Write(@"PlcA\POUs\MAIN.TcPOU", Pou("MAIN", "{0a1b2c3d-0000-4000-8000-0000000000a4}", "IF Fill.x THEN END_IF"));
        Write(@"PlcB\POUs\MAIN.TcPOU", Pou("MAIN", "{0a1b2c3d-0000-4000-8000-0000000000b4}", "nB := 2;"));
        _index = new PlcProjectIndex(_root);
    }

    public void Dispose()
    {
        _index.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Pou(string name, string id, string body, params (string Name, string Id)[] actions)
        => "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
           "<TcPlcObject Version=\"1.1.0.1\" ProductVersion=\"3.1.4026.27\">\r\n" +
           $"  <POU Name=\"{name}\" Id=\"{id}\" SpecialFunc=\"None\">\r\n" +
           $"    <Declaration><![CDATA[PROGRAM {name}\r\nVAR\r\nEND_VAR\r\n]]></Declaration>\r\n" +
           $"    <Implementation>\r\n      <ST><![CDATA[{body}]]></ST>\r\n    </Implementation>\r\n" +
           string.Concat(actions.Select(a =>
               $"    <Action Name=\"{a.Name}\" Id=\"{a.Id}\">\r\n      <Implementation>\r\n        <ST><![CDATA[;]]></ST>\r\n      </Implementation>\r\n    </Action>\r\n")) +
           "  </POU>\r\n</TcPlcObject>\r\n";

    [Fact]
    public void An_action_belongs_to_the_pou_above_it_not_to_an_object_of_its_name()
    {
        var owner = SfcCodeContext.ChartOwner(_index, "TIPC^PlcA^PlcA Project^POUs^PRG_A^ActRun");
        Assert.Equal("PRG_A", owner?.Name);
        var code = SfcCodeContext.FromTreePath(_index, "TIPC^PlcA^PlcA Project^POUs^PRG_A^ActRun")!;
        Assert.NotEmpty(code.FindStepReferences("Run"));
    }

    [Fact]
    public void One_name_in_two_plc_projects_is_told_apart_by_the_tree_path()
    {
        Assert.Contains("PlcB", SfcCodeContext.ChartOwner(_index, "TIPC^PlcB^PlcB Project^POUs^MAIN")!.RelativePath);
        Assert.Contains("PlcA", SfcCodeContext.ChartOwner(_index, "TIPC^PlcA^PlcA Project^POUs^MAIN")!.RelativePath);
        // A path that names neither project: no guess.
        Assert.Null(SfcCodeContext.ChartOwner(_index, "MAIN"));
    }
}
