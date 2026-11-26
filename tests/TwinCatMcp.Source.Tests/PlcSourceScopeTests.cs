using System.Text;
using TwinCatMcp.Source;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// Mirrors a real repository layout: the solution's TwinCAT project under PLC\, its PLC project referenced
/// through _Config\PLC\PLC1.xti, and an unrelated copy (ExamplePlc2\) holding objects with the same names.
/// </summary>
public sealed class PlcSourceScopeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"plc-scope-{Guid.NewGuid():N}");

    public PlcSourceScopeTests()
    {
        Write(@"Example.sln",
            "Microsoft Visual Studio Solution File, Format Version 12.00\r\n" +
            "Project(\"{B1E792BE-AA5F-4E3C-8C82-674BF9C0715B}\") = \"ExamplePlc1\", \"PLC\\ExamplePlc1.tsproj\", \"{8134DE72-08DB-418D-8CA3-E6BA0BB8207A}\"\r\nEndProject\r\n" +
            "Project(\"{BACAAE27-5D5D-4513-97FF-0FED82FEF961}\") = \"OPC UA Server\", \"OPC UA Server\\OPC UA Server.tcconnproj\", \"{999DC5BC-A3E9-4BF0-AADF-8DBB465F74CF}\"\r\nEndProject\r\n");
        Write(@"PLC\ExamplePlc1.tsproj", "<TcSmProject><Project><Plc><Project File=\"PLC1.xti\"/></Plc></Project></TcSmProject>");
        Write(@"PLC\_Config\PLC\PLC1.xti", "<TcSmItem><Project Name=\"PLC1\" PrjFilePath=\"..\\..\\PLC1\\PLC1.plcproj\"/></TcSmItem>");
        Write(@"PLC\PLC1\PLC1.plcproj", "<Project/>");
        Write(@"PLC\PLC1\POUs\FB_Blink.TcPOU", Pou("FB_Blink"));
        Write(@"PLC\SafePLC\SafePLC.splcproj", "<Project/>");
        Write(@"ExamplePlc2\PLC1\POUs\FB_Blink.TcPOU", Pou("FB_Blink"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Solution_scope_is_the_referenced_plc_project_folder()
    {
        var scope = PlcSourceScope.Directories(Path.Combine(_root, "Example.sln"));

        Assert.Equal([Path.Combine(_root, "PLC", "PLC1")], scope);
    }

    [Fact]
    public void Index_with_scope_no_longer_sees_the_unrelated_copy()
    {
        using var index = new PlcProjectIndex(_root);
        Assert.Equal(2, index.Find("FB_Blink").Count);

        index.Reroot(_root, PlcSourceScope.Directories(Path.Combine(_root, "Example.sln")));

        var match = Assert.Single(index.Find("FB_Blink"));
        Assert.Equal(Path.Combine("PLC", "PLC1", "POUs", "FB_Blink.TcPOU"), match.RelativePath);
    }

    [Fact]
    public void Tsproj_without_plc_references_scopes_to_its_folder()
    {
        Write(@"Other\Other.tsproj", "<TcSmProject/>");

        Assert.Equal([Path.Combine(_root, "Other")], PlcSourceScope.Directories(Path.Combine(_root, "Other", "Other.tsproj")));
    }

    [Fact]
    public void Solution_without_twincat_projects_falls_back_to_its_folder()
    {
        Write(@"Empty\Empty.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\r\n");

        Assert.Equal([Path.Combine(_root, "Empty")], PlcSourceScope.Directories(Path.Combine(_root, "Empty", "Empty.sln")));
    }

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static string Pou(string name) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TcPlcObject Version="1.1.0.1">
          <POU Name="{name}" Id="{Guid.NewGuid():B}" SpecialFunc="None">
            <Declaration><![CDATA[FUNCTION_BLOCK {name}
        ]]></Declaration>
            <Implementation>
              <ST><![CDATA[]]></ST>
            </Implementation>
          </POU>
        </TcPlcObject>
        """;
}
