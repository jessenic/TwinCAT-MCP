using TwinCatMcp.Hmi.Files;

namespace TwinCatMcp.Hmi.Tests.Files;

/// <summary>
/// Golden tests for the Files-mode registry writers. The "before" texts have the layout TE2000 writes (CRLF, two-space
/// JSON indent, no final newline in tchmiconfig.json, Content items with a SubType, Folder items with and without a
/// trailing backslash, a lower-case 'packages.config' between upper-case items); the expected texts follow what the IDE
/// wrote for the same adds on a real project (docs/HMI.md, "Registries: what the IDE writes"): MSBuild's sorted insert (ordinal, ignoring
/// case) into the first item group with that item type, a Folder item with a trailing backslash per new folder, the
/// user control's JSON with DependentUpon, and tchmiconfig entries in url order with the IDE's field sets.
/// </summary>
public sealed class HmiFilesRegistryTests : IDisposable
{
    private static string Crlf(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    internal static readonly string Hmiproj = Crlf("""
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="4.0" DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup>
            <ProjectGuid>11111111-2222-3333-4444-555555555555</ProjectGuid>
          </PropertyGroup>
          <ItemGroup>
            <Folder Include="Controls" />
            <Folder Include="Fonts\" />
            <Folder Include="Pages" />
            <Folder Include="Server\ADS\" />
            <Content Include=".gitignore">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Controls\Motor.usercontrol">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Controls\Motor.usercontrol.json">
              <SubType>Content</SubType>
              <DependentUpon>Controls\Motor.usercontrol</DependentUpon>
            </Content>
            <Content Include="Localization\en-US.localization">
              <SubType>Content</SubType>
            </Content>
            <Content Include="packages.config">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Pages\Motors.content">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Pages\Valves.content">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Server\ADS\ADS.Config.default.json">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Desktop.view">
              <SubType>Content</SubType>
            </Content>
          </ItemGroup>
          <!-- <ItemGroup><Content Include="Commented\Out.content" /></ItemGroup> -->
        </Project>
        """);

    internal static readonly string Tchmiconfig = Crlf("""
        {
          "$schema": "./../../Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi/Schema/TchmiConfig.Schema.json",
          "basePath": "./Beckhoff.TwinCAT.HMI.Framework",
          "startupView": "Desktop.view",
          "loginPage": "",
          "activeTheme": "Base",
          "userControls": [
            {
              "url": "Controls/Motor.usercontrol"
            }
          ],
          "controls": [],
          "content": [
            {
              "url": "Pages/Motors.content",
              "preload": false,
              "keepAlive": false,
              "loadSync": false,
              "preloadBindings": false
            },
            {
              "url": "Pages/Valves.content",
              "preload": false,
              "keepAlive": false,
              "loadSync": false,
              "preloadBindings": false
            }
          ],
          "views": [
            {
              "url": "Desktop.view",
              "preload": false,
              "keepAlive": false,
              "preloadBindings": false
            }
          ],
          "userFunctions": []
        }
        """).TrimEnd('\r', '\n');

    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "FilesRegistry", Guid.NewGuid().ToString("N"));

    public HmiFilesRegistryTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "HMI", "Properties"));
        File.WriteAllText(Path.Combine(_root, "HMI", "HMI.hmiproj"), Hmiproj);
        File.WriteAllText(Path.Combine(_root, "HMI", "Properties", "tchmiconfig.json"), Tchmiconfig);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string Project => Path.Combine(_root, "HMI");
    private string HmiprojPath => Path.Combine(Project, "HMI.hmiproj");

    private (string Hmiproj, string Config) Create(HmiNewItemKind kind, string url)
    {
        var plan = HmiFilesRegistry.PlanCreate(Project, HmiprojPath, kind, url);
        foreach (var file in plan)
            File.WriteAllText(file.FullPath, file.NewText);
        return (plan[0].NewText, plan[1].NewText);
    }

    [Fact]
    public void A_content_in_an_existing_folder_adds_one_item_and_one_entry_in_sorted_place()
    {
        var (project, config) = Create(HmiNewItemKind.Content, "Pages/Pumps.content");
        Assert.Equal(Hmiproj.Replace(
            "    <Content Include=\"Pages\\Valves.content\">",
            "    <Content Include=\"Pages\\Pumps.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n    <Content Include=\"Pages\\Valves.content\">"), project);
        Assert.Equal(Tchmiconfig.Replace(
            "    {\r\n      \"url\": \"Pages/Valves.content\",",
            "    {\r\n      \"url\": \"Pages/Pumps.content\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"loadSync\": false,\r\n      \"preloadBindings\": false\r\n    },\r\n    {\r\n      \"url\": \"Pages/Valves.content\","), config);
    }

    [Fact]
    public void Sorting_ignores_case_so_a_new_folder_lands_after_packages_config()
    {
        // "Pages2\..." > "packages.config" ignoring case, < "Server\...": as the IDE placed "Pages\..." in a project
        // whose existing pages live elsewhere. "Overview.view" < "packages.config" ('O' < 'p' ignoring case).
        var (project, _) = Create(HmiNewItemKind.Content, "Screens/Sub/Deep.content");
        Assert.Contains("    <Folder Include=\"Pages\" />\r\n    <Folder Include=\"Screens\\\" />\r\n    <Folder Include=\"Screens\\Sub\\\" />\r\n    <Folder Include=\"Server\\ADS\\\" />", project);
        Assert.Contains("    <Content Include=\"Pages\\Valves.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Screens\\Sub\\Deep.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Server\\ADS\\ADS.Config.default.json\">", project);

        var (withView, config) = Create(HmiNewItemKind.View, "Overview.view");
        Assert.Contains("    <Content Include=\"Localization\\en-US.localization\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Overview.view\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"packages.config\">", withView);
        // Views: sorted by url like the other lists, so "Overview.view" goes after "Desktop.view" (the end).
        Assert.EndsWith("    {\r\n      \"url\": \"Overview.view\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ],\r\n  \"userFunctions\": []\r\n}", config);
        Assert.Contains("<!-- <ItemGroup><Content Include=\"Commented\\Out.content\" /></ItemGroup> -->\r\n</Project>", withView);
    }

    [Fact]
    public void A_user_control_registers_both_files_with_dependent_upon_and_its_entry()
    {
        var (project, config) = Create(HmiNewItemKind.UserControl, "Widgets/Gauge.usercontrol");
        Assert.Contains("    <Folder Include=\"Fonts\\\" />\r\n    <Folder Include=\"Pages\" />\r\n    <Folder Include=\"Server\\ADS\\\" />\r\n    <Folder Include=\"Widgets\\\" />\r\n" +
                        "    <Content Include=\".gitignore\">", project);
        // Nothing sorts after "Widgets\...", so it goes after the last Content item (the unsorted "Desktop.view" tail).
        Assert.Contains("    <Content Include=\"Desktop.view\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Widgets\\Gauge.usercontrol\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Widgets\\Gauge.usercontrol.json\">\r\n      <SubType>Content</SubType>\r\n      <DependentUpon>Widgets\\Gauge.usercontrol</DependentUpon>\r\n    </Content>\r\n" +
                        "  </ItemGroup>", project);
        Assert.Contains("  \"userControls\": [\r\n    {\r\n      \"url\": \"Controls/Motor.usercontrol\"\r\n    },\r\n    {\r\n      \"url\": \"Widgets/Gauge.usercontrol\"\r\n    }\r\n  ],", config);

        // An existing folder without a Folder item but with items in it gets none (the IDE tree already shows it).
        var (again, _) = Create(HmiNewItemKind.UserControl, "Controls/Pump.usercontrol");
        Assert.DoesNotContain("<Folder Include=\"Controls\\\" />", again);
        Assert.Contains("    <Content Include=\"Controls\\Motor.usercontrol.json\">\r\n      <SubType>Content</SubType>\r\n      <DependentUpon>Controls\\Motor.usercontrol</DependentUpon>\r\n    </Content>\r\n" +
                        "    <Content Include=\"Controls\\Pump.usercontrol\">", again);
    }

    [Fact]
    public void Creating_twice_changes_nothing_the_second_time()
    {
        Create(HmiNewItemKind.Content, "Pages/Pumps.content");
        var project = File.ReadAllText(HmiprojPath);
        var config = File.ReadAllText(Path.Combine(Project, "Properties", "tchmiconfig.json"));
        var plan = HmiFilesRegistry.PlanCreate(Project, HmiprojPath, HmiNewItemKind.Content, "Pages/Pumps.content");
        Assert.All(plan, f => Assert.False(f.Changes));
        Assert.Equal(project, plan[0].NewText);
        Assert.Equal(config, plan[1].NewText);
    }

    [Fact]
    public void An_empty_list_gets_its_first_entry_in_the_indented_layout()
    {
        var text = HmiFilesRegistry.AddRegistryEntry(Crlf("{\n  \"views\": [],\n  \"content\": []\n}"), HmiNewItemKind.Content, "Pages/A.content");
        Assert.Equal(Crlf("{\n  \"views\": [],\n  \"content\": [\n    {\n      \"url\": \"Pages/A.content\",\n      \"preload\": false,\n      \"keepAlive\": false,\n      \"loadSync\": false,\n      \"preloadBindings\": false\n    }\n  ]\n}"), text);
        Assert.Throws<FormatException>(() => HmiFilesRegistry.AddRegistryEntry("{ \"content\": [] }", HmiNewItemKind.UserControl, "Controls/X.usercontrol"));
    }

    [Fact]
    public void Settings_are_replaced_in_place_and_unknown_keys_refused()
    {
        var text = HmiFilesRegistry.SetConfigValues(Tchmiconfig, new Dictionary<string, string> { ["startupView"] = "Overview.view", ["loginPage"] = "Login.html" });
        Assert.Equal(Tchmiconfig.Replace("\"startupView\": \"Desktop.view\"", "\"startupView\": \"Overview.view\"").Replace("\"loginPage\": \"\"", "\"loginPage\": \"Login.html\""), text);
        Assert.Same(Tchmiconfig, HmiFilesRegistry.SetConfigValues(Tchmiconfig, new Dictionary<string, string> { ["activeTheme"] = "Base" }));
        Assert.Throws<ArgumentException>(() => HmiFilesRegistry.SetConfigValues(Tchmiconfig, new Dictionary<string, string> { ["locale"] = "en" }));
    }

    [Fact]
    public void Root_ids_get_the_IDE_suffix_when_taken()
    {
        Assert.Equal("Pumps", HmiFilesRegistry.UniqueRootId("Pumps", new HashSet<string> { "Valves" }));
        Assert.Equal("Pumps_1", HmiFilesRegistry.UniqueRootId("Pumps", new HashSet<string> { "Pumps" }));
        Assert.Equal("Pumps_2", HmiFilesRegistry.UniqueRootId("Pumps", new HashSet<string> { "Pumps", "Pumps_1" }));
    }
}
