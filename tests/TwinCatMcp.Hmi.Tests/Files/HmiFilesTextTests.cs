using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Tests.Files;

/// <summary>The span editors behind Files mode: JSON and .hmiproj text, item templates, the Files-mode guard, nuget.exe.</summary>
public sealed class HmiFilesTextTests
{
    private static string Crlf(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    [Fact]
    public void Json_spans_cover_exactly_their_values()
    {
        const string text = "{\n  \"a\": [1, {\"b\": \"x\\\"y\"}],\n  // comment\n  \"c\": null,\n}";
        var json = HmiJsonText.Parse(text);
        var b = Assert.IsType<HmiJsonScalar>(json.Find("a", 1, "b"));
        Assert.Equal("\"x\\\"y\"", text[b.Start..b.End]);
        Assert.Equal("x\"y", b.StringValue);
        Assert.Equal(3, b.Depth);
        Assert.Equal("null", ((HmiJsonScalar)json.Find("c")!).Raw);
        Assert.Null(json.Find("a", 5));
        Assert.Equal("\n", json.NewLine);
        Assert.Equal("  ", json.IndentUnit);
        Assert.Throws<FormatException>(() => HmiJsonText.Parse("{\"a\": }"));
        Assert.Throws<FormatException>(() => HmiJsonText.Parse("{} x"));
    }

    [Fact]
    public void Array_inserts_follow_the_indented_layout_at_any_depth()
    {
        var text = Crlf("{\n  \"outer\": {\n    \"list\": [\n      \"b\"\n    ]\n  }\n}");
        var json = HmiJsonText.Parse(text);
        var list = (HmiJsonArray)json.Find("outer", "list")!;
        Assert.Equal(Crlf("{\n  \"outer\": {\n    \"list\": [\n      \"a\",\n      \"b\"\n    ]\n  }\n}"), HmiJsonText.Apply(text, [json.InsertIntoArray(list, 0, "a")]));
        Assert.Equal(Crlf("{\n  \"outer\": {\n    \"list\": [\n      \"b\",\n      {\n        \"k\": true\n      }\n    ]\n  }\n}"),
            HmiJsonText.Apply(text, [json.InsertIntoArray(list, 1, new List<KeyValuePair<string, object?>> { new("k", true) })]));
    }

    [Fact]
    public void Strings_are_escaped_like_Newtonsoft_keeping_non_ascii()
    {
        Assert.Equal("\"Motor é \\\"1\\\" \\\\ \\n\"", HmiJsonText.Quote("Motor é \"1\" \\ \n"));
        Assert.Equal("[]", HmiJsonText.Render(Array.Empty<object>(), 0, "  ", "\n"));
        Assert.Equal("{\n  \"n\": 2.5,\n  \"s\": null\n}", HmiJsonText.Render(new Dictionary<string, object?> { ["n"] = 2.5, ["s"] = null }, 0, "  ", "\n"));
    }

    [Fact]
    public void Project_file_without_an_item_group_of_the_type_gets_a_new_group()
    {
        var text = Crlf("<Project>\n  <ItemGroup>\n    <None Include=\"a.txt\" />\n  </ItemGroup>\n</Project>");
        var result = HmiProjectFileText.Parse(text).AddItems([new HmiNewProjectItem("Content", "Pages\\A.content", [new("SubType", "Content")])]);
        Assert.Equal(Crlf("<Project>\n  <ItemGroup>\n    <None Include=\"a.txt\" />\n  </ItemGroup>\n  <ItemGroup>\n    <Content Include=\"Pages\\A.content\">\n      <SubType>Content</SubType>\n    </Content>\n  </ItemGroup>\n</Project>"), result);
        var parsed = HmiProjectFileText.Parse(result);
        Assert.NotNull(parsed.Find("pages\\a.content", "Content"));
        Assert.True(parsed.HasFolder("Pages\\"));
        Assert.False(parsed.HasFolder("Other"));
    }

    [Fact]
    public void Project_file_items_in_a_conditioned_group_are_not_used_as_the_anchor()
    {
        var text = Crlf("<Project>\n  <ItemGroup Condition=\"'$(X)'=='1'\">\n    <Content Include=\"Z.content\" />\n  </ItemGroup>\n  <ItemGroup>\n    <Content Include=\"B.content\" />\n  </ItemGroup>\n</Project>");
        var result = HmiProjectFileText.Parse(text).AddItems([new HmiNewProjectItem("Content", "A.content", [])]);
        Assert.Contains(Crlf("  <ItemGroup>\n    <Content Include=\"A.content\" />\n    <Content Include=\"B.content\" />"), result);
        Assert.Throws<FormatException>(() => HmiProjectFileText.Parse("<NotAProject/>"));
    }

    [Fact]
    public void Item_templates_fill_in_the_name_and_the_relative_schema_path()
    {
        var empty = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "no-templates");
        Assert.Equal(HmiItemTemplates.BuiltInContent.Replace("$TargetIdentifier$", "Pumps"), HmiItemTemplates.Page(HmiNewItemKind.Content, "Pumps", empty));
        Assert.Contains("id=\"Overview\"", HmiItemTemplates.Page(HmiNewItemKind.View, "Overview", empty));
        var root = Path.Combine(Path.GetTempPath(), "sln");
        var json = HmiItemTemplates.UserControlConfig(Path.Combine(root, "HMI", "Controls", "Gauge.usercontrol.json"),
            Path.Combine(root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5", "runtimes", "native1.12-tchmi"), empty);
        Assert.Equal("{\r\n  \"$schema\": \"./../../Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi/Schema/UserControlConfig.Schema.json\",\r\n  \"parameters\": []\r\n}\r\n", json);
    }

    [Fact]
    public void Files_mode_is_explicit_and_refused_while_a_server_or_IDE_holds_the_project()
    {
        Assert.False(HmiFilesModeGuard.Requested(null));
        Assert.False(HmiFilesModeGuard.Requested("ide"));
        Assert.True(HmiFilesModeGuard.Requested(" Files "));
        Assert.Throws<ArgumentException>(() => HmiFilesModeGuard.Requested("disk"));

        HmiEngineeringServer Server(int pid, int? parent, bool parentAlive, bool xae, bool listening) =>
            new(pid, null, @"C:\p\HMI", "http://127.0.0.1:3010", null, 3010, parent, parentAlive, xae ? "TcXaeShell" : "other", xae, listening, Stale: !parentAlive || !listening);

        Assert.Null(HmiFilesModeGuard.Refusal("HMI", [], null));
        var xae = HmiFilesModeGuard.Refusal("HMI", [Server(10, 4242, true, true, true)], null);
        Assert.Contains("4242", xae);
        Assert.Contains("attach_xae_shell", xae);
        // A server still starting (not listening yet) whose XAE runs holds the project too.
        Assert.NotNull(HmiFilesModeGuard.Refusal("HMI", [Server(10, 4242, true, true, false)], null));
        // A leftover server whose XAE is gone and that does not listen does not.
        Assert.Null(HmiFilesModeGuard.Refusal("HMI", [Server(10, 4242, false, true, false)], null));
        // The scratch server this MCP started only serves files.
        Assert.Null(HmiFilesModeGuard.Refusal("HMI", [Server(11, 77, true, false, true)], 11));
        Assert.Contains("never stops processes it did not start", HmiFilesModeGuard.Refusal("HMI", [Server(12, 77, true, false, true)], 11));
        // An orphaned server (its XAE ended, docs/HMI.md) that still listens keeps serving the folder, maybe wired to a PLC.
        var orphan = HmiFilesModeGuard.Refusal("HMI", [Server(13, 4242, false, false, true)], null);
        Assert.NotNull(orphan);
        Assert.Contains("13", orphan);
    }

    [Fact]
    public void Ide_holders_are_found_from_solution_paths_on_command_lines()
    {
        Assert.Equal([@"C:\Projects\Demo\Demo.sln"], HmiXaeHolders.SolutionTokens("\"C:\\Program Files\\TcXaeShell.exe\" \"C:\\Projects\\Demo\\Demo.sln\" /rootsuffix x").ToArray());
        Assert.Equal([@"D:\a\b.slnx"], HmiXaeHolders.SolutionTokens(@"devenv.exe D:\a\b.slnx").ToArray());
        Assert.Empty(HmiXaeHolders.SolutionTokens("TcXaeShell.exe -Embedding"));
        Assert.True(HmiXaeHolders.IsIdeProcessName("TcXaeShell.exe"));
        Assert.True(HmiXaeHolders.IsIdeProcessName("devenv.exe"));
        Assert.False(HmiXaeHolders.IsIdeProcessName("TcHmiSrv.exe"));

        Assert.True(HmiXaeHolders.TitleNamesSolution("Demo - TcXaeShell", "Demo"));
        Assert.True(HmiXaeHolders.TitleNamesSolution("demo (Running) - Microsoft Visual Studio", "Demo"));
        Assert.True(HmiXaeHolders.TitleNamesSolution("Demo", "Demo"));
        Assert.False(HmiXaeHolders.TitleNamesSolution("Demo2 - TcXaeShell", "Demo"));
        Assert.False(HmiXaeHolders.TitleNamesSolution("Start Page - TcXaeShell", "Demo"));

        var root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "holders", Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "HMI");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(root, "Demo" + Guid.NewGuid().ToString("N")[..6] + ".sln"), "");
        try
        {
            Assert.Single(HmiXaeHolders.CandidateSolutions(null, project), s => s.StartsWith(Path.Combine(root, "Demo"), StringComparison.OrdinalIgnoreCase));
            // No IDE has this temp solution open.
            Assert.Empty(HmiXaeHolders.Find(null, project));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public void Nuget_is_found_without_downloading_and_sources_must_be_folders()
    {
        var folder = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "nuget", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var exe = Path.Combine(folder, "nuget.exe");
            File.WriteAllText(exe, "");
            Assert.Equal((Path.GetFullPath(exe), "parameter"), HmiNuGetRestore.FindNuGet(exe, _ => null));
            Assert.Equal("TWINCAT_MCP_NUGET", HmiNuGetRestore.FindNuGet(null, n => n == "TWINCAT_MCP_NUGET" ? exe : null)!.Value.Source);
            Assert.Throws<ArgumentException>(() => HmiNuGetRestore.FindNuGet(Path.Combine(folder, "missing.exe"), _ => null));
            if (!File.Exists(HmiNuGetRestore.Te2000NuGet))
                Assert.Equal("PATH", HmiNuGetRestore.FindNuGet(null, n => n == "PATH" ? folder : null)!.Value.Source);
            Assert.True(HmiNuGetRestore.IsLocalSource(folder));
            Assert.True(HmiNuGetRestore.IsLocalSource(@"\\server\feed"));
            Assert.False(HmiNuGetRestore.IsLocalSource("https://api.nuget.org/v3/index.json"));
            Assert.False(HmiNuGetRestore.IsLocalSource("relative\\feed"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
