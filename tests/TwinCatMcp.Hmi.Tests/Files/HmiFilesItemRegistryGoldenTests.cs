using System.Text;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Files;

namespace TwinCatMcp.Hmi.Tests.Files;

/// <summary>
/// The Files-mode registry writers for scripts, renames, moves and deletes against what TE2000 wrote. The same
/// sequence (four scripts, a function rename and move, contents and a user control created, renamed in place and
/// moved, then deleted, a folder deleted) was run in Ide mode and in Files mode on two scratch copies of a real
/// project; after every step the .hmiproj, tchmiconfig.json and tsconfig files were byte-identical, except the order
/// of dependencyFiles entries the IDE added within one session (docs/HMI.md, "Registries: what the IDE
/// writes"). Fixtures/IdeLifecycle replays that sequence with neutral names on the IDE's layout (CRLF .hmiproj and
/// tchmiconfig.json without final newline, LF tsconfig), so the expected texts are the IDE's rules:
/// <list type="bullet">
/// <item>.hmiproj: MSBuild's sorted insert (ordinal ignoring case: "MachinesB\" sorts before "Machines\"); a Folder item
/// per new folder; a .function.json with DependentUpon; an in-place rename keeps the element where it is; a move
/// re-inserts it; deleting a file keeps its Folder item, deleting a folder removes it.</item>
/// <item>tchmiconfig.json: userFunctions, content, views and userControls in url order; dependencyFiles appended and
/// renamed in place.</item>
/// <item>tsconfig files: appended; a renamed script removed and appended again.</item>
/// </list>
/// </summary>
public sealed class HmiFilesItemRegistryGoldenTests : IDisposable
{
    private static readonly string Golden = Path.Combine(AppContext.BaseDirectory, "Fixtures", "IdeLifecycle");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "IdeLifecycle", Guid.NewGuid().ToString("N"));
    private string Hmiproj => Path.Combine(_root, "HMI.hmiproj");
    private string Config => Path.Combine(_root, "Properties", "tchmiconfig.json");

    public HmiFilesItemRegistryGoldenTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Properties"));
        File.Copy(Path.Combine(Golden, "HMI.hmiproj.txt"), Hmiproj); // .txt: the SDK leaves *.*proj files out of None items
        File.Copy(Path.Combine(Golden, "tchmiconfig.json"), Config);
        File.Copy(Path.Combine(Golden, "tsconfig.json"), Path.Combine(_root, "tsconfig.json"));
        File.Copy(Path.Combine(Golden, "tsconfig.json"), Path.Combine(_root, "tsconfig.tpl.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string Fixture(string name) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Golden, name)));

    private string Read(string path) => Encoding.UTF8.GetString(File.ReadAllBytes(path));

    private void Apply(IReadOnlyList<HmiPlannedFile> plan)
    {
        foreach (var file in plan.Where(f => f.Changes))
            File.WriteAllBytes(file.FullPath, file.Encode());
    }

    private void Script(string stem, bool function = true)
        => Apply(HmiFilesItemRegistry.PlanScript(_root, Hmiproj, stem + ".ts", function ? stem + ".function.json" : null, stem + ".js", "JavaScript"));

    private void Move(bool inPlace, params (string Old, string New)[] moves)
        => Apply(HmiFilesItemRegistry.PlanRename(_root, Hmiproj, moves, inPlace: inPlace));

    private static int IndexOf(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{value}' not found");
        return index;
    }

    [Fact]
    public void The_IDE_sequence_gives_the_IDE_registries()
    {
        Script("Calc/FormatSpeed");
        var afterFirst = Read(Config);
        Assert.Contains("  \"userFunctions\": [\r\n    {\r\n      \"url\": \"Calc/FormatSpeed.js\"\r\n    },\r\n    {\r\n      \"url\": \"Scripts/Legacy.js\"", afterFirst);
        Assert.Contains("      \"type\": \"JavaScript\"\r\n    },\r\n    {\r\n      \"name\": \"Calc/FormatSpeed.js\",\r\n      \"description\": \"\",\r\n      \"type\": \"JavaScript\"\r\n    }\r\n  ],", afterFirst);
        Assert.Contains("    <Folder Include=\"Calc\\\" />\r\n    <Folder Include=\"Fonts\\\" />", Read(Hmiproj));
        Assert.EndsWith("\"Scripts/Legacy.ts\",\n    \"Calc/FormatSpeed.ts\"\n  ]\n}", Read(Path.Combine(_root, "tsconfig.tpl.json")));

        Script("Scripts/ScaleValue");
        Assert.DoesNotContain("<Folder Include=\"Scripts", Read(Hmiproj));
        Script("Calc/InitCalc", function: false);
        Assert.DoesNotContain("\"url\": \"Calc/InitCalc.js\"", Read(Config));
        Script("Alpha/ClampValue");

        // A function rename (stage + AddExistingItem_2 + DeleteChild in the IDE) and a move to another folder.
        Move(false, ("Calc/FormatSpeed.ts", "Calc/FormatRate.ts"), ("Calc/FormatSpeed.function.json", "Calc/FormatRate.function.json"));
        Move(false, ("Scripts/ScaleValue.ts", "Calc/ScaleValue.ts"), ("Scripts/ScaleValue.function.json", "Calc/ScaleValue.function.json"));
        var config = Read(Config);
        Assert.True(IndexOf(config, "\"name\": \"Calc/FormatRate.js\"") < IndexOf(config, "\"name\": \"Calc/InitCalc.js\""), "dependencyFiles renamed in place");
        Assert.True(IndexOf(config, "\"url\": \"Calc/ScaleValue.js\"") < IndexOf(config, "\"url\": \"Scripts/Legacy.js\""), "userFunctions re-sorted");
        Assert.EndsWith("\"Calc/InitCalc.ts\",\n    \"Alpha/ClampValue.ts\",\n    \"Calc/FormatRate.ts\",\n    \"Calc/ScaleValue.ts\"\n  ]\n}", Read(Path.Combine(_root, "tsconfig.json")));

        // Contents: created, renamed in place (the .hmiproj element stays where it is), moved (re-inserted).
        Apply(HmiFilesRegistry.PlanCreate(_root, Hmiproj, HmiNewItemKind.Content, "Machines/Temp.content"));
        Apply(HmiFilesRegistry.PlanCreate(_root, Hmiproj, HmiNewItemKind.Content, "Machines/Beta.content"));
        Move(true, ("Machines/Temp.content", "Machines/Alpha.content"));
        var project = Read(Hmiproj);
        Assert.True(IndexOf(project, "Machines\\Beta.content") < IndexOf(project, "Machines\\Alpha.content"), "in-place rename keeps the element's place");
        config = Read(Config);
        Assert.True(IndexOf(config, "\"url\": \"Machines/Alpha.content\"") < IndexOf(config, "\"url\": \"Machines/Beta.content\""), "content re-sorted");
        Move(false, ("Machines/Alpha.content", "MachinesB/Temp3.content"));
        project = Read(Hmiproj);
        Assert.True(IndexOf(project, "<Folder Include=\"MachinesB\\\" />") < IndexOf(project, "<Folder Include=\"Machines\\\" />"));
        Assert.True(IndexOf(project, "MachinesB\\Temp3.content") < IndexOf(project, "Machines\\Beta.content"));

        // A user control with its JSON: created, renamed in place, moved.
        Apply(HmiFilesRegistry.PlanCreate(_root, Hmiproj, HmiNewItemKind.UserControl, "Machines/Gauge.usercontrol"));
        Move(true, ("Machines/Gauge.usercontrol", "Machines/Dial.usercontrol"), ("Machines/Gauge.usercontrol.json", "Machines/Dial.usercontrol.json"));
        Assert.Contains("    <Content Include=\"Machines\\Dial.usercontrol.json\">\r\n      <SubType>Content</SubType>\r\n      <DependentUpon>Machines\\Dial.usercontrol</DependentUpon>", Read(Hmiproj));
        Move(false, ("Machines/Dial.usercontrol", "MachinesB/Dial.usercontrol"), ("Machines/Dial.usercontrol.json", "MachinesB/Dial.usercontrol.json"));

        // Deletes: a content (its folder's Folder item stays), a function, a user control, a folder, a code-behind.
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["MachinesB/Temp3.content"]));
        Assert.Contains("<Folder Include=\"MachinesB\\\" />", Read(Hmiproj));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["Calc/ScaleValue.ts", "Calc/ScaleValue.function.json"]));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["MachinesB/Dial.usercontrol", "MachinesB/Dial.usercontrol.json"]));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["Machines", "Machines/Beta.content"], "Machines"));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["Calc/InitCalc.ts"]));

        Assert.Equal(Fixture("final.HMI.hmiproj.txt"), Read(Hmiproj));
        Assert.Equal(Fixture("final.tchmiconfig.json"), Read(Config));
        Assert.Equal(Fixture("final.tsconfig.json"), Read(Path.Combine(_root, "tsconfig.json")));
        Assert.Equal(Fixture("final.tsconfig.json"), Read(Path.Combine(_root, "tsconfig.tpl.json")));
    }

    [Fact]
    public void Deleting_everything_added_restores_the_original_bytes()
    {
        var hmiproj = Read(Hmiproj);
        var config = Read(Config);
        var tsconfig = Read(Path.Combine(_root, "tsconfig.json"));
        Script("Calc/FormatSpeed");
        Apply(HmiFilesRegistry.PlanCreate(_root, Hmiproj, HmiNewItemKind.Content, "Pages/Pumps.content"));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["Pages/Pumps.content"]));
        Apply(HmiFilesItemRegistry.PlanRemove(_root, Hmiproj, ["Calc", "Calc/FormatSpeed.ts", "Calc/FormatSpeed.function.json"], "Calc"));
        Assert.Equal(hmiproj, Read(Hmiproj));
        Assert.Equal(config, Read(Config));
        Assert.Equal(tsconfig, Read(Path.Combine(_root, "tsconfig.json")));
    }

    [Fact]
    public void A_renamed_entry_keeps_its_other_fields_and_settings_follow()
    {
        Move(true, ("Pages/Motors.content", "Pages/Drives.content"));
        var config = Read(Config);
        Assert.Contains("      \"url\": \"Pages/Drives.content\",\r\n      \"preload\": true,", config);
        Assert.DoesNotContain("Pages/Motors.content", config);
        Assert.Contains("<Content Include=\"Pages\\Drives.content\">", Read(Hmiproj));

        Apply(HmiFilesItemRegistry.PlanRename(_root, Hmiproj, [("Desktop.view", "Main.view")], startupView: "Main.view", inPlace: true));
        config = Read(Config);
        Assert.Contains("\"startupView\": \"Main.view\",", config);
        Assert.Contains("\"url\": \"Main.view\",", config);
    }

    [Fact]
    public void An_ES_module_script_is_registered_as_EsModule_with_IncludeAs()
    {
        Apply(HmiFilesItemRegistry.PlanScript(_root, Hmiproj, "Functions/FormatSpeed.ts", "Functions/FormatSpeed.function.json", "Functions/FormatSpeed.js", "EsModule"));
        Assert.Contains("    <Content Include=\"Functions\\FormatSpeed.ts\">\r\n      <SubType>Content</SubType>\r\n      <IncludeAs>JavascriptModule</IncludeAs>\r\n    </Content>", Read(Hmiproj));
        Assert.Contains("\"name\": \"Functions/FormatSpeed.js\",\r\n      \"description\": \"\",\r\n      \"type\": \"EsModule\"", Read(Config));
    }

    [Fact]
    public void Planning_twice_changes_nothing_more_and_a_missing_array_is_refused()
    {
        Script("Calc/FormatSpeed");
        var plan = HmiFilesItemRegistry.PlanScript(_root, Hmiproj, "Calc/FormatSpeed.ts", "Calc/FormatSpeed.function.json", "Calc/FormatSpeed.js", "JavaScript");
        Assert.All(plan, f => Assert.False(f.Changes, f.Url));

        File.WriteAllText(Config, "{\r\n  \"startupView\": \"Desktop.view\"\r\n}");
        Assert.Throws<FormatException>(() => HmiFilesItemRegistry.PlanScript(_root, Hmiproj, "Calc/Other.ts", "Calc/Other.function.json", "Calc/Other.js", "JavaScript"));
    }
}
