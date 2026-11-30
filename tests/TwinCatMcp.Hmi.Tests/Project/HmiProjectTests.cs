using TwinCatMcp.Hmi.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Project;

public class HmiProjectTests(ITestOutputHelper output)
{
    [Fact]
    public void LoadsPropertiesFromTheUnconditionalPropertyGroup()
    {
        using var mini = new MiniProject();
        var project = HmiProject.Load(mini.HmiprojPath);

        Assert.Equal("HMI", project.Name);
        Assert.Equal(mini.HmiDirectory, project.Directory);
        Assert.Equal(mini.Root, project.SolutionDirectory);
        Assert.Equal("Mini HMI", project.Properties.Title);
        Assert.Equal("de-DE", project.Properties.DefaultLanguage);
        Assert.Equal(3999, project.Properties.CommunicationServerPort);
        Assert.Equal(13999, project.Properties.CommunicationServerAuthPort);
        Assert.Equal("14.19.60.1", project.Properties.HmiRecent);
        Assert.Equal("[1.12,]", project.Properties.TcHmiCreatorVersion);
        Assert.Equal("14.x", project.Generation);
        Assert.Empty(project.LoadIssues);
    }

    [Fact]
    public void ResolvesTmcFilesAgainstTheSolutionFolder()
    {
        using var mini = new MiniProject();
        var tmc = Assert.Single(HmiProject.Load(mini.HmiprojPath).Properties.TmcFiles);

        Assert.Equal(@"Mini\PLC1\PLC1.tmc", tmc.FileName);
        Assert.Equal("PLC1", tmc.RootNamespace);
        Assert.False(tmc.IsFromSolution);
        Assert.True(tmc.Exists);
        Assert.Equal(Path.Combine(mini.Root, "Mini", "PLC1", "PLC1.tmc"), tmc.FullPath);
    }

    [Fact]
    public void ClassifiesAndMergesItems()
    {
        using var mini = new MiniProject();
        var project = HmiProject.Load(mini.HmiprojPath);
        HmiProjectItem Item(string url) => Assert.Single(project.Items, i => i.Url == url);

        Assert.Equal(HmiItemKind.View, Item("Desktop.view").Kind);
        Assert.Equal(HmiItemKind.Content, Item("Pages/Main.content").Kind);
        Assert.Equal(HmiItemKind.UserControl, Item("Controls/Motor.usercontrol").Kind);
        var config = Item("Controls/Motor.usercontrol.json");
        Assert.Equal(HmiItemKind.UserControlConfig, config.Kind);
        Assert.Equal(@"Controls\Motor.usercontrol", config.DependentUpon);
        Assert.Equal(@"Controls\Motor.usercontrol.json", config.Include);

        // Listed twice (once "DependentUpon" itself, once with IncludeAs): one item, no self-dependency.
        var format = Item("Functions/Format.ts");
        Assert.Equal(HmiItemKind.Function, format.Kind);
        Assert.Null(format.DependentUpon);
        Assert.Equal("JavascriptModule", format.IncludeAs);
        Assert.Equal(HmiItemKind.FunctionDescription, Item("Functions/Format.function.json").Kind);
        Assert.Equal(HmiItemKind.Script, Item("Scripts/Esm.ts").Kind);
        Assert.Equal(HmiItemKind.Theme, Item("Themes/Base/Base.theme").Kind);
        Assert.Equal(HmiItemKind.Stylesheet, Item("Themes/Base/Style.css").Kind);
        Assert.Equal(HmiItemKind.Localization, Item("Localization/de-DE.localization").Kind);
        Assert.Equal(HmiItemKind.Image, Item("Images/Logo.png").Kind);
        Assert.Equal(HmiItemKind.Font, Item("Fonts/Roboto.woff").Kind);
        Assert.Equal(HmiItemKind.Json, Item("Properties/tchmiconfig.json").Kind);
        Assert.Equal(HmiItemKind.Other, Item("packages.config").Kind);

        Assert.True(Item("Desktop.view").Exists);
        Assert.False(Item("Pages/Missing.content").Exists);
        Assert.Equal(["Pages", "Controls", "Functions", "Scripts", "Properties"], project.Folders);
    }

    [Fact]
    public void ReadsTchmiconfig()
    {
        using var mini = new MiniProject();
        var config = HmiProject.Load(mini.HmiprojPath).Config;

        Assert.NotNull(config);
        Assert.Equal(["Desktop.view"], config.Views);
        Assert.Equal(["Pages/Main.content"], config.Content);
        Assert.Equal(["Controls/Motor.usercontrol"], config.UserControls);
        Assert.Equal(["Functions/Format.js", "Functions/Stale.js", "Functions/Deleted.js"], config.UserFunctions);
        Assert.Contains(config.DependencyFiles, d => d.Name == "Fonts/Fonts.css" && d.Type == "Stylesheet");
        Assert.Equal("Base", config.ActiveTheme);
        Assert.Equal(["Themes/Base/Base.theme", "Themes/Base/Style.css"], Assert.Single(config.Themes).Resources.Select(r => r.Name));
        Assert.Equal("Localization/de-DE.localization", config.Languages["de-DE"]);
        Assert.Equal("Desktop.view", config.StartupView);
        Assert.Null(config.LoginPage);
        Assert.Equal(1366, config.ViewportWidth);
        Assert.Equal(768, config.ViewportHeight);

        var id = Assert.Single(config.InternalSymbols, s => s.Name == "SelectedMotorId");
        Assert.Equal("tchmi:general#/definitions/INT32", id.Type);
        Assert.Equal("0", id.ValueSummary);
        Assert.True(id.Persist);
        Assert.False(id.ReadOnly);
        Assert.Equal("""{"Motor":{"Speed":12.5,"Name":"Démarrer"}}""", Assert.Single(config.InternalSymbols, s => s.Name == "SelectedMotor").ValueSummary);
        var password = Assert.Single(config.InternalSymbols, s => s.Name == "DefaultPassword");
        Assert.Null(password.ValueSummary);
        Assert.True(password.ReadOnly);
    }

    [Fact]
    public void ReadsTsconfigAndPackages()
    {
        using var mini = new MiniProject();
        var project = HmiProject.Load(mini.HmiprojPath);

        Assert.Equal("tsconfig.json", project.Tsconfig?.SourceFile);
        Assert.Equal("none", project.Tsconfig?.Module);
        Assert.Equal(["Functions/Format.ts", "Functions/Stale.ts"], project.Tsconfig?.Files);
        Assert.Equal(["Beckhoff.TwinCAT.HMI.Framework", "Beckhoff.TwinCAT.HMI.Controls"], project.Packages.Select(p => p.Id));
        Assert.All(project.Packages, p => Assert.False(p.Restored));

        Directory.CreateDirectory(Path.Combine(mini.Root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5"));
        Assert.True(HmiProject.Load(mini.HmiprojPath).Packages[0].Restored);
    }

    [Fact]
    public void FallsBackToTsconfigTemplate()
    {
        using var mini = new MiniProject();
        mini.Delete("tsconfig.json");
        mini.Write("tsconfig.tpl.json", """{ "compilerOptions": { "module": "ES2020" } }""");

        var tsconfig = HmiProject.Load(mini.HmiprojPath).Tsconfig;

        Assert.Equal("tsconfig.tpl.json", tsconfig?.SourceFile);
        Assert.Equal("ES2020", tsconfig?.Module);
    }

    [Fact]
    public void BrokenOptionalFilesBecomeIssues()
    {
        using var mini = new MiniProject();
        mini.Write(@"Properties\tchmiconfig.json", "{ \"views\": [ ");
        mini.Write("tsconfig.json", "not json");
        mini.Write("packages.config", "<packages>");

        var project = HmiProject.Load(mini.HmiprojPath);

        Assert.Null(project.Config);
        Assert.Null(project.Tsconfig);
        Assert.Empty(project.Packages);
        Assert.Equal(["INVALID_CONFIG", "INVALID_TSCONFIG", "INVALID_PACKAGES_CONFIG"], project.LoadIssues.Select(i => i.Code));
        Assert.Contains(project.CheckConsistency(), i => i.Code == "INVALID_CONFIG");
    }

    [Fact]
    public void MissingConfigIsAnIssue()
    {
        using var mini = new MiniProject();
        mini.Delete(@"Properties\tchmiconfig.json");

        var project = HmiProject.Load(mini.HmiprojPath);

        Assert.Null(project.Config);
        Assert.Equal("MISSING_CONFIG", Assert.Single(project.LoadIssues).Code);
    }

    [Fact]
    public void MissingOrInvalidHmiprojThrows()
    {
        using var mini = new MiniProject();
        Assert.Throws<FileNotFoundException>(() => HmiProject.Load(Path.Combine(mini.HmiDirectory, "Nope.hmiproj")));
        mini.Write("Broken.hmiproj", "<Project>");
        Assert.Throws<InvalidDataException>(() => HmiProject.Load(Path.Combine(mini.HmiDirectory, "Broken.hmiproj")));
    }

    [Theory]
    [InlineData("14.19.60.1", null, "[1.12,]", "14.x")]
    [InlineData("14.3.585", null, null, "14.x")]
    [InlineData("1.12.760.37", "12.760.37", "[1.12,]", "1.12")]
    [InlineData("1.10.1336.404", null, null, "1.10")]
    [InlineData(null, "14.4.5", "[1.12,]", "14.x")]
    [InlineData(null, "12.760.37", null, "1.12")]
    [InlineData(null, null, "[1.12,]", "1.12")]
    [InlineData(null, null, null, null)]
    public void DetectsGeneration(string? recent, string? framework, string? creator, string? expected)
        => Assert.Equal(expected, HmiProject.DetectGeneration(recent, framework, creator));

    [Fact]
    public void ConsistencyCheckReportsEveryIssueCode()
    {
        using var mini = new MiniProject();
        var issues = HmiProject.Load(mini.HmiprojPath).CheckConsistency();
        var found = issues.Select(i => $"{i.Code} {i.Path}").ToHashSet();

        string[] expected =
        [
            "MISSING_FILE Pages/Missing.content",
            "UNREGISTERED_FILE Pages/OnDiskOnly.content",
            "UNREGISTERED_USERCONTROL Controls/Valve.usercontrol",
            "UNREGISTERED_FUNCTION Functions/Unregistered.function.json",
            "STALE_REGISTRY_ENTRY Functions/Deleted.js",
            "TS_NOT_COMPILED Functions/Stale.ts",
            "ORPHAN_SCRIPT Scripts/Orphan.js",
            "ESM_IN_MODULE_NONE Scripts/Esm.ts",
            "CONTENT_NOT_REGISTERED Pages/Unlisted.content",
            "CONTENT_NOT_REGISTERED Pages/OnDiskOnly.content",
        ];
        Assert.Equal(expected.Order(), found.Order());
        Assert.Equal(HmiIssueSeverity.Error, Assert.Single(issues, i => i.Code == "UNREGISTERED_USERCONTROL").Severity);
        Assert.Equal(HmiIssueSeverity.Error, Assert.Single(issues, i => i.Code == "MISSING_FILE").Severity);
        Assert.Equal(HmiIssueSeverity.Info, issues.First(i => i.Code == "CONTENT_NOT_REGISTERED").Severity);
        Assert.Equal(issues.OrderBy(i => i.Severity).ToList(), issues); // errors first
    }

    [Fact]
    public void TsWithoutJsIsNotCompiled()
    {
        using var mini = new MiniProject();
        mini.Delete(@"Functions\Format.js");

        var issues = HmiProject.Load(mini.HmiprojPath).CheckConsistency();

        Assert.Contains(issues, i => i.Code == "TS_NOT_COMPILED" && i.Path == "Functions/Format.ts" && i.Message.Contains("no compiled"));
        // The registered Format.js is missing only because it is not compiled: not also a stale entry.
        Assert.DoesNotContain(issues, i => i.Code == "STALE_REGISTRY_ENTRY" && i.Path == "Functions/Format.js");
    }

    [Fact]
    public void ModuleSyntaxIsFineWhenTsconfigUsesModules()
    {
        using var mini = new MiniProject();
        mini.Write("tsconfig.json", """{ "compilerOptions": { "module": "ES2020" } }""");

        Assert.DoesNotContain(HmiProject.Load(mini.HmiprojPath).CheckConsistency(), i => i.Code == "ESM_IN_MODULE_NONE");
    }

    [Fact]
    public void RegisteredJsOutsideTheProjectIsUnregisteredNotOrphan()
    {
        using var mini = new MiniProject();
        mini.Write(@"Properties\tchmiconfig.json", File.ReadAllText(Path.Combine(mini.HmiDirectory, "Properties", "tchmiconfig.json"))
            .Replace("""{ "url": "Functions/Deleted.js" }""", """{ "url": "Scripts/Orphan.js" }"""));

        var issues = HmiProject.Load(mini.HmiprojPath).CheckConsistency();

        Assert.Contains(issues, i => i.Code == "UNREGISTERED_FILE" && i.Path == "Scripts/Orphan.js");
        Assert.DoesNotContain(issues, i => i.Code == "ORPHAN_SCRIPT");
    }

    [HmiCorpusFact]
    public void RealProject14x()
    {
        var project = HmiProject.Load(HmiCorpus.Hmiproj(HmiCorpus.Project14));
        output.WriteLine($"tsconfig module {project.Tsconfig?.Module}, startup view {project.Config?.StartupView}");

        Assert.Equal("14.x", project.Generation);
        Assert.NotNull(project.Config);
        Assert.EndsWith(".view", project.Config.StartupView);
        // A .tmc the project lists resolves to a full path, also outside the HMI folder (next to it, in the PLC project).
        Assert.All(project.Properties.TmcFiles, tmc =>
        {
            output.WriteLine($"tmc {tmc.FullPath} exists={tmc.Exists}");
            Assert.EndsWith(".tmc", tmc.FullPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(Path.IsPathFullyQualified(tmc.FullPath));
        });

        var issues = project.CheckConsistency();
        Report(issues);
        Assert.All(issues.Where(i => i.Code == "ORPHAN_SCRIPT"), i => Assert.EndsWith(".js", i.Path, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(issues, i => i.Path?.StartsWith("backup_", StringComparison.OrdinalIgnoreCase) == true);
    }

    [HmiCorpusFact(HmiCorpus.Project112Variable)]
    public void RealProjectGeneration112()
    {
        var project = HmiProject.Load(HmiCorpus.Hmiproj(HmiCorpus.Project112));

        Assert.Equal("1.12", project.Generation);
        // The code-behind .ts files a 1.12 project lists are functions.
        var codeBehind = project.Items.Where(i => i.Url.StartsWith("CodeBehind/", StringComparison.OrdinalIgnoreCase) && i.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(codeBehind);
        Assert.All(codeBehind, i => Assert.Equal(HmiItemKind.Function, i.Kind));
        var issues = project.CheckConsistency();
        Report(issues);
        Assert.DoesNotContain(issues, i => i.Code == "UNREGISTERED_FUNCTION");
    }

    private void Report(IEnumerable<HmiProjectIssue> issues)
    {
        foreach (var issue in issues)
            output.WriteLine($"{issue.Severity} {issue.Code} {issue.Path}");
    }
}
