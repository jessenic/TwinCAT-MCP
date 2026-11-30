using System.Text;
using TwinCatMcp.Hmi.Files;

namespace TwinCatMcp.Hmi.Tests.Files;

/// <summary>
/// Files mode against what TE2000 itself wrote. Fixtures/IdeCreate holds the files and registry elements the IDE
/// created for a view at the root (Conveyor.view), a content in a new folder (Machines/Pumps.content) and a user
/// control in that folder (Machines/Valve.usercontrol), captured byte for byte by the gated E2E test
/// HmiFilesModeE2eTests (TWINCAT_E2E_HMI_CAPTURE) on TE2000 14.19.60.1 with Framework 14.4.x, the random folder name
/// replaced by "Machines" and the framework version by 14.4.5.
/// </summary>
public sealed class HmiIdeGoldenTests
{
    private static readonly string Golden = Path.Combine(AppContext.BaseDirectory, "Fixtures", "IdeCreate");

    // A folder that does not exist, so the built-in templates are used, not the ones installed on this machine.
    private static readonly string NoTemplates = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "no-templates-" + Guid.NewGuid().ToString("N"));

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(Golden, name));

    private static string FixtureText(string name) => Encoding.UTF8.GetString(Fixture(name));

    [Theory]
    [InlineData(HmiNewItemKind.View, "Conveyor", "Conveyor.view")]
    [InlineData(HmiNewItemKind.Content, "Pumps", "Pumps.content")]
    [InlineData(HmiNewItemKind.UserControl, "Valve", "Valve.usercontrol")]
    public void New_pages_are_byte_for_byte_what_the_IDE_writes(HmiNewItemKind kind, string name, string fixture)
    {
        var text = HmiItemTemplates.Page(kind, name, NoTemplates);
        Assert.Equal(Fixture(fixture), TwinCatMcp.Hmi.Authoring.HmiFileText.ForNewFile(text).Encode(text));
        // The templates installed by TE2000 (when there are any) give the same bytes.
        Assert.Equal(FixtureText(fixture), HmiItemTemplates.Page(kind, name));
    }

    [Fact]
    public void A_user_controls_json_is_byte_for_byte_what_the_IDE_writes()
    {
        var root = Path.Combine(Path.GetTempPath(), "solution");
        var text = HmiItemTemplates.UserControlConfig(Path.Combine(root, "HMI", "Machines", "Valve.usercontrol.json"),
            Path.Combine(root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5", "runtimes", "native1.12-tchmi"), NoTemplates);
        Assert.Equal(Fixture("Valve.usercontrol.json"), TwinCatMcp.Hmi.Authoring.HmiFileText.ForNewFile(text).Encode(text));
    }

    private const string Hmiproj =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n" +
        "  <ItemGroup>\r\n    <Folder Include=\"Images\\\" />\r\n  </ItemGroup>\r\n" +
        "  <ItemGroup>\r\n    <Content Include=\"Desktop.view\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
        "    <Content Include=\"Pages\\Motors.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n  </ItemGroup>\r\n</Project>";

    private const string Config =
        "{\r\n  \"startupView\": \"Desktop.view\",\r\n  \"userControls\": [],\r\n  \"content\": [\r\n    {\r\n      \"url\": \"Pages/Motors.content\",\r\n" +
        "      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"loadSync\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ],\r\n" +
        "  \"views\": [\r\n    {\r\n      \"url\": \"Desktop.view\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ]\r\n}";

    /// <summary>The item elements of a captured .hmiproj snippet, each from its indent to its end tag.</summary>
    private static List<string> Elements(string snippet)
    {
        var elements = new List<string>();
        var current = new StringBuilder();
        foreach (var line in snippet.Split("\r\n").Where(l => l.Length > 0))
        {
            if (line.StartsWith("    <", StringComparison.Ordinal) && !line.StartsWith("    </", StringComparison.Ordinal) && current.Length > 0)
            {
                elements.Add(current.ToString());
                current.Clear();
            }
            current.Append(current.Length > 0 ? "\r\n" : "").Append(line);
        }
        if (current.Length > 0)
            elements.Add(current.ToString());
        return elements;
    }

    [Theory]
    [InlineData(HmiNewItemKind.View, "Conveyor.view", "Conveyor")]
    [InlineData(HmiNewItemKind.Content, "Machines/Pumps.content", "Pumps")]
    [InlineData(HmiNewItemKind.UserControl, "Machines/Valve.usercontrol", "Valve")]
    public void Registry_elements_are_written_as_the_IDE_writes_them(HmiNewItemKind kind, string url, string fixture)
    {
        var project = HmiFilesRegistry.AddProjectItems(Hmiproj, kind, url);
        foreach (var element in Elements(FixtureText(fixture + ".hmiproj-items.txt")))
        {
            Assert.DoesNotContain(element, Hmiproj);
            Assert.Contains(element + "\r\n", project);
        }
        var config = HmiFilesRegistry.AddRegistryEntry(Config, kind, url);
        var entry = FixtureText(fixture + ".tchmiconfig-entry.txt");
        Assert.DoesNotContain(entry, Config);
        Assert.Contains(entry, config);
    }
}
