using System.Text.Json;
using System.Text.Json.Nodes;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Tests.Project;

/// <summary>Cases found on real projects that the mini fixture did not cover.</summary>
public class HmiProjectEdgeCaseTests
{
    [Fact]
    public void MsBuildEscapedIncludeResolvesToTheRealFile()
    {
        // Seen on a real project: the IDE writes "fan %281%29.svg" for the file "fan (1).svg".
        using var mini = new MiniProject();
        File.Copy(Path.Combine(mini.HmiDirectory, "Images", "Logo.png"), Path.Combine(mini.HmiDirectory, "Images", "Logo (1).png"));
        File.Copy(Path.Combine(mini.HmiDirectory, "Pages", "Main.content"), Path.Combine(mini.HmiDirectory, "Pages", "Café page (2).content"));
        EditHmiproj(mini, text => text.Replace("""<Content Include="Images\Logo.png">""", """
            <Content Include="Images\Logo %281%29.png" />
            <Content Include="Pages\Café page %282%29.content" />
            <Content Include="Images\Logo.png">
            """));

        var project = HmiProject.Load(mini.HmiprojPath);

        var logo = Assert.Single(project.Items, i => i.Url == "Images/Logo (1).png");
        Assert.Equal(@"Images\Logo %281%29.png", logo.Include);
        Assert.True(logo.Exists);
        var page = Assert.Single(project.Items, i => i.Url == "Pages/Café page (2).content");
        Assert.True(page.Exists);
        var issues = project.CheckConsistency();
        Assert.DoesNotContain(issues, i => i.Code == "MISSING_FILE" && i.Path != "Pages/Missing.content");
        Assert.DoesNotContain(issues, i => i.Code == "UNREGISTERED_FILE" && i.Path == "Pages/Café page (2).content");
    }

    [Fact]
    public void CloneTimestampsDoNotCountAsUncompiled()
    {
        // git writes Foo.js, then Foo.ts a millisecond later (seen on two real projects).
        using var mini = new MiniProject();
        var js = Path.Combine(mini.HmiDirectory, "Functions", "Format.js");
        File.SetLastWriteTimeUtc(Path.Combine(mini.HmiDirectory, "Functions", "Format.ts"), File.GetLastWriteTimeUtc(js).AddMilliseconds(1));

        var issues = HmiProject.Load(mini.HmiprojPath).CheckConsistency();

        Assert.DoesNotContain(issues, i => i.Code == "TS_NOT_COMPILED" && i.Path == "Functions/Format.ts");
        Assert.Contains(issues, i => i.Code == "TS_NOT_COMPILED" && i.Path == "Functions/Stale.ts"); // an hour apart
    }

    [Theory]
    [InlineData("Default", null)]                                   // the framework's built-in login page
    [InlineData("/Beckhoff.TwinCAT.HMI.Controls/Login.html", null)] // a package resource
    [InlineData("http://example.invalid/login.html", null)]
    [InlineData("/Pages/Missing.html", "Pages/Missing.html")]       // root-relative project file
    [InlineData("Pages/Missing.html", "Pages/Missing.html")]
    [InlineData(@"Pages\Missing.html", "Pages/Missing.html")]
    public void LoginPageIsCheckedOnlyWhenItIsAProjectFile(string loginPage, string? expectedStale)
    {
        using var mini = new MiniProject();
        EditConfig(mini, config => config["loginPage"] = loginPage);

        var stale = HmiProject.Load(mini.HmiprojPath).CheckConsistency()
            .Where(i => i.Code == "STALE_REGISTRY_ENTRY" && i.Message.Contains("loginPage"))
            .Select(i => i.Path)
            .ToList();

        Assert.Equal(expectedStale is null ? [] : [expectedStale], stale);
    }

    [Fact]
    public void ExistingRootRelativeLoginPageIsNotStale()
    {
        using var mini = new MiniProject();
        mini.Write(@"Pages\LoginPage.html", "<html></html>");
        EditConfig(mini, config => config["loginPage"] = "/Pages/LoginPage.html");

        Assert.DoesNotContain(HmiProject.Load(mini.HmiprojPath).CheckConsistency(), i => i.Code == "STALE_REGISTRY_ENTRY" && i.Message.Contains("loginPage"));
    }

    [Fact]
    public void BackslashRegistrationsMatchFiles()
    {
        using var mini = new MiniProject();
        EditConfig(mini, config =>
        {
            config["userControls"] = new JsonArray(new JsonObject { ["url"] = @"Controls\Motor.usercontrol" }, new JsonObject { ["url"] = @"Controls\Valve.usercontrol" });
            config["content"] = new JsonArray(new JsonObject { ["url"] = @"Pages\Main.content" }, new JsonObject { ["url"] = @"Pages\Unlisted.content" });
        });

        var issues = HmiProject.Load(mini.HmiprojPath).CheckConsistency();

        Assert.DoesNotContain(issues, i => i.Code == "UNREGISTERED_USERCONTROL");
        Assert.DoesNotContain(issues, i => i.Code == "CONTENT_NOT_REGISTERED" && i.Path == "Pages/Unlisted.content");
    }

    [Fact]
    public void SolutionDirectoryIsTheSolutionThatListsTheProject()
    {
        // A PLC-only solution inside the HMI folder must not become the base for packages and TMC paths.
        using var mini = new MiniProject();
        File.WriteAllText(Path.Combine(mini.HmiDirectory, "PlcOnly.sln"), """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{B1E792BE-AA5F-4E3C-8C82-674BF9C0715B}") = "Mini", "..\Mini\Mini.tsproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            """);
        Directory.CreateDirectory(Path.Combine(mini.Root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5"));

        var project = HmiProject.Load(mini.HmiprojPath);

        Assert.Equal(mini.Root, project.SolutionDirectory);
        Assert.True(project.Packages[0].Restored);
        Assert.True(Assert.Single(project.Properties.TmcFiles).Exists);
    }

    [Fact]
    public void LaterPropertyGroupOverridesAnEarlierOne()
    {
        using var mini = new MiniProject();
        EditHmiproj(mini, text => text.Replace("  <ItemGroup>", "  <PropertyGroup><HmiTitle>Overridden</HmiTitle></PropertyGroup>\n  <ItemGroup>", StringComparison.Ordinal));

        Assert.Equal("Overridden", HmiProject.Load(mini.HmiprojPath).Properties.Title);
    }

    [Fact]
    public void LongSymbolValueIsNotCutInsideASurrogatePair()
    {
        using var mini = new MiniProject();
        // Written by hand: a serializer would escape the emoji. Raw JSON: a quote, 75 letters, then an emoji whose
        // high surrogate is character 76, exactly where an 80-character cut falls.
        var path = Path.Combine(mini.HmiDirectory, "Properties", "tchmiconfig.json");
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace("\"internal\": {", "\"internal\": { \"Long\": { \"value\": \"" + new string('a', 75) + "😀😀😀😀\", \"type\": \"x\" },"));

        var summary = Assert.Single(HmiProject.Load(mini.HmiprojPath).Config!.InternalSymbols, s => s.Name == "Long").ValueSummary;

        Assert.NotNull(summary);
        Assert.EndsWith("...", summary);
        Assert.False(char.IsHighSurrogate(summary[^4]));
        JsonSerializer.Serialize(summary, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    [Theory]
    [InlineData("http://127.0.0.1:3003", 3003)]
    [InlineData("https://*:1010", 1010)]
    [InlineData("http://+:3000/", 3000)]
    [InlineData("http://0.0.0.0:2020", 2020)]
    [InlineData("http://127.0.0.1", 80)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("nonsense", null)]
    public void ReadsTheEndpointPort(string? endpoint, int? expected)
        => Assert.Equal(expected, HmiEngineeringServerLocator.PortOf(endpoint));

    private static void EditHmiproj(MiniProject mini, Func<string, string> edit)
    {
        var text = File.ReadAllText(mini.HmiprojPath);
        var edited = edit(text);
        Assert.NotEqual(text, edited);
        File.WriteAllText(mini.HmiprojPath, edited);
    }

    private static void EditConfig(MiniProject mini, Action<JsonObject> edit)
    {
        var path = Path.Combine(mini.HmiDirectory, "Properties", "tchmiconfig.json");
        var config = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(config);
        File.WriteAllText(path, config.ToJsonString());
    }
}
