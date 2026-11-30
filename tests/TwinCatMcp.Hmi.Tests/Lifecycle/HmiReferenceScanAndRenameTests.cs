using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Lifecycle;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Lifecycle;

/// <summary>
/// The places a delete counts as uses beyond the structured search (JavaScript actions, relative stylesheet URLs,
/// script calls), function, login page and startup view renames, and package removal checks.
/// </summary>
public sealed class HmiReferenceScanAndRenameTests : IDisposable
{
    private readonly MiniProject _mini = new();

    public void Dispose() => _mini.Dispose();

    private HmiWorkspace Workspace() => HmiWorkspace.Load(_mini.HmiprojPath);

    private const string DesktopWithJavaScriptAction =
        "<div id=\"Desktop\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\" data-tchmi-width=\"1366\" data-tchmi-height=\"768\">\r\n" +
        "  <div id=\"MainRegion\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\"></div>\r\n" +
        "  <div id=\"Button1\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\">\r\n" +
        "    <script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\">\r\n" +
        "    [{\"event\":\"Button1.onPressed\",\"actions\":[{\"objectType\":\"JavaScript\",\"active\":true,\"sourceLines\":[\"TcHmi.Controls.get('MainRegion').setTargetContent('Pages/Main.content');\",\"TcHmi.Functions.HMI.Format(1);\"],\"injectContextObject\":false,\"asyncWait\":true,\"waitMode\":\"Synchronous\"}]}]\r\n" +
        "    </script>\r\n" +
        "  </div>\r\n" +
        "  <div id=\"Speed\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%f%TcHmi.Functions.HMI.Format(%s%PLC1.MAIN.rSpeed%/s%)%/f%\"></div>\r\n" +
        "</div>\r\n";

    // --- delete: reference scan -------------------------------------------------------------------------------

    [Fact]
    public void A_content_loaded_by_a_JavaScript_trigger_action_is_a_reference()
    {
        _mini.Write("Desktop.view", DesktopWithJavaScriptAction);
        // The rename rewriter sees this place, and so must the delete.
        Assert.Equal(1, HmiReferenceRewriter.Rewrite(File.ReadAllText(Path.Combine(_mini.HmiDirectory, "Desktop.view")), "Pages/Main.content", "Pages/Other.content").Rewritten);
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Pages/Main.content");
        var reference = Assert.Single(plan.References);
        Assert.Equal("Desktop.view", reference.Page);
        Assert.Equal("Button1", reference.ControlId);
    }

    [Fact]
    public void An_image_used_by_a_theme_stylesheet_through_a_relative_url_is_a_reference()
    {
        _mini.Write("Themes/Base/Style.css", ".logo { background-image: url(\"../../Images/Logo.png\"); }\n");
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Images/Logo.png");
        var reference = Assert.Single(plan.References);
        Assert.Equal("Themes/Base/Style.css", reference.Page);
        Assert.Equal("script text", reference.Where);
    }

    [Theory]
    [InlineData("url(\"../Images/Logo.png\")")] // resolves to Themes/Images/Logo.png
    [InlineData("url(\"../../Other/Images/Logo.png\")")]
    [InlineData("url(\"Images/Logo.png.bak\")")]
    public void A_relative_url_that_resolves_elsewhere_is_not_a_reference(string css)
    {
        _mini.Write("Themes/Base/Style.css", ".logo { background-image: " + css + "; }\n");
        Assert.Empty(HmiItemLifecycle.PlanDelete(Workspace(), "Images/Logo.png").References);
    }

    [Fact]
    public void A_function_called_from_another_script_or_a_JavaScript_action_is_a_reference()
    {
        _mini.Write("Scripts/Esm.ts", "export function show(v: number) { return TcHmi.Functions.HMI.Format(v); }\n");
        _mini.Write("Desktop.view", DesktopWithJavaScriptAction);
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Functions/Format.ts");
        Assert.Contains(plan.References, r => r.Page == "Scripts/Esm.ts" && r.Line == 1);
        Assert.Contains(plan.References, r => r.Page == "Desktop.view" && r.ControlId == "Button1");
        Assert.Contains(plan.References, r => r.Page == "Desktop.view" && r.ControlId == "Speed");
    }

    [Fact]
    public void A_bare_call_counts_only_inside_the_functions_namespace()
    {
        _mini.Write("Scripts/Esm.ts", "module TcHmi.Functions.HMI {\n    export function Twice(v: number) { return Format(v) + Format(v); }\n}\n");
        Assert.Contains(HmiItemLifecycle.PlanDelete(Workspace(), "Functions/Format.ts").References, r => r.Page == "Scripts/Esm.ts" && r.Line == 2);

        _mini.Write("Scripts/Esm.ts", "module Other {\n    export function Twice(v: number) { return Format(v); }\n}\n");
        Assert.DoesNotContain(HmiItemLifecycle.PlanDelete(Workspace(), "Functions/Format.ts").References, r => r.Page == "Scripts/Esm.ts");
    }

    [Fact]
    public void A_longer_function_name_is_not_a_reference()
    {
        _mini.Write("Scripts/Esm.ts", "export const f = TcHmi.Functions.HMI.FormatSpeed;\n");
        Assert.DoesNotContain(HmiItemLifecycle.PlanDelete(Workspace(), "Functions/Format.ts").References, r => r.Page == "Scripts/Esm.ts");
    }

    // --- rename: function, login page, startup view -------------------------------------------------------------

    [Fact]
    public void A_function_rename_renames_its_description_and_rewrites_the_calls()
    {
        _mini.Write("Desktop.view", DesktopWithJavaScriptAction);
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Functions/Format.ts", "Functions/FormatSpeed.ts", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.True(plan.SameFolder);
        Assert.False(plan.RenamesInPlace);
        Assert.Equal(["Functions/FormatSpeed.function.json"], plan.NewDependents);
        Assert.Equal("FormatSpeed", plan.NewFunctionName);
        Assert.Equal("TcHmi.Functions.HMI.FormatSpeed", plan.NewQualifiedFunctionName);
        var edit = Assert.Single(plan.Edits);
        Assert.Equal("Desktop.view", edit.Page);
        Assert.Equal(2, edit.Rewritten);
        // The compiled script is listed as a dependency file in the fixture; the IDE does not rename that entry.
        Assert.Contains(plan.Leftovers, l => l.Where == "tchmiconfig dependencyFiles");

        var rewritten = HmiItemLifecycle.RewritePage(plan, File.ReadAllText(Path.Combine(_mini.HmiDirectory, "Desktop.view"))).Text;
        Assert.Contains("%f%TcHmi.Functions.HMI.FormatSpeed(%s%PLC1.MAIN.rSpeed%/s%)%/f%", rewritten);
        Assert.Contains("TcHmi.Functions.HMI.FormatSpeed(1);", rewritten);
        Assert.DoesNotContain("HMI.Format(", rewritten);
    }

    [Fact]
    public void A_function_move_without_a_new_name_rewrites_nothing()
    {
        _mini.Write("Desktop.view", DesktopWithJavaScriptAction);
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Functions/Format.ts", "Functions/Text/Format.ts", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.False(plan.SameFolder);
        Assert.Empty(plan.Edits);
        Assert.Equal("TcHmi.Functions.HMI.Format", plan.NewQualifiedFunctionName);
    }

    [Fact]
    public void A_function_description_and_code_take_the_new_name()
    {
        var json = File.ReadAllText(Path.Combine(_mini.HmiDirectory, "Functions", "Format.function.json"));
        var description = HmiFunctionRename.RewriteDescription(json, "Format", "FormatSpeed", "Format", "FormatSpeed");
        Assert.Equal(2, description.Rewritten);
        Assert.Contains("\"function\": { \"name\": \"FormatSpeed\", \"namespace\": \"TcHmi.Functions.HMI\"", description.Text);
        Assert.Contains("{ \"name\": \"FormatSpeed.js\", \"type\": \"JavaScript\"", description.Text);
        // Nothing else moved: same text apart from the two values.
        Assert.Equal(json.Length + 2 * "Speed".Length, description.Text.Length);

        var code = File.ReadAllText(Path.Combine(_mini.HmiDirectory, "Functions", "Format.ts"));
        var script = HmiFunctionRename.RewriteScript(code, "Format", "FormatSpeed", "TcHmi.Functions.HMI");
        Assert.Equal(3, script.Rewritten);
        Assert.Contains("export function FormatSpeed(value: number)", script.Text);
        Assert.Contains("registerFunctionEx('FormatSpeed', 'TcHmi.Functions.HMI', TcHmi.Functions.HMI.FormatSpeed);", script.Text);
        Assert.Contains("value.toFixed(1)", script.Text);
    }

    [Fact]
    public void A_function_description_with_arguments_named_like_the_function_keeps_them()
    {
        const string json = "{ \"function\": { \"arguments\": [ { \"name\": \"Format\" } ], \"name\": \"Format\" } }";
        var rewrite = HmiFunctionRename.RewriteDescription(json, "Format", "Other", "Format", "Other");
        Assert.Equal("{ \"function\": { \"arguments\": [ { \"name\": \"Format\" } ], \"name\": \"Other\" } }", rewrite.Text);
    }

    [Fact]
    public void A_flat_function_description_is_read_and_renamed_at_its_root()
    {
        _mini.Write("Functions/Format.function.json",
            "{ \"apiVersion\": 1, \"name\": \"Format\", \"namespace\": \"TcHmi.Functions.HMI\", \"arguments\": [ { \"name\": \"value\" } ], \"dependencyFiles\": [ { \"name\": \"Format.js\" } ] }");
        var item = HmiItemLifecycle.Describe(Workspace().Project, "Functions/Format.ts");
        Assert.Equal("TcHmi.Functions.HMI.Format", item.QualifiedFunctionName);
        var rewrite = HmiFunctionRename.RewriteDescription(File.ReadAllText(Path.Combine(_mini.HmiDirectory, "Functions", "Format.function.json")), "Format", "Speed", "Format", "Speed");
        Assert.Equal("{ \"apiVersion\": 1, \"name\": \"Speed\", \"namespace\": \"TcHmi.Functions.HMI\", \"arguments\": [ { \"name\": \"value\" } ], \"dependencyFiles\": [ { \"name\": \"Speed.js\" } ] }", rewrite.Text);
    }

    [Fact]
    public void The_login_page_moves_with_a_rename_through_the_ide_setting()
    {
        _mini.Write("Login.html", "<html></html>");
        var config = Path.Combine(_mini.HmiDirectory, "Properties", "tchmiconfig.json");
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"loginPage\": \"\"", "\"loginPage\": \"/Login.html\""));
        var hmiproj = File.ReadAllText(_mini.HmiprojPath);
        File.WriteAllText(_mini.HmiprojPath, hmiproj.Replace("<Folder Include=\"Pages\\\" />", "<Folder Include=\"Pages\\\" />\r\n    <Content Include=\"Login.html\" />"));

        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Login.html", "Pages/Login.html", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.True(plan.ChangesLoginPage);
        Assert.Equal("/Pages/Login.html", plan.NewLoginPage);
        Assert.False(plan.ChangesStartupView);
    }

    [Fact]
    public void Moving_the_startup_view_sets_the_new_one_through_the_ide_instead_of_leaving_it_dangling()
    {
        // delete_hmi_item refuses the startup view; a move instead points the setting at the copy before the original
        // is removed (MoveHmiItemAsync applies NewStartupView between AddExistingItem_2 and DeleteChild).
        Assert.Contains(HmiItemLifecycle.PlanDelete(Workspace(), "Desktop.view").Refusals, r => r.Contains("startup view"));
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Desktop.view", "Views/Desktop.view", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.False(plan.SameFolder);
        Assert.True(plan.ChangesStartupView);
        Assert.Equal("Views/Desktop.view", plan.NewStartupView);
    }

    // --- packages ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://builduser:S3CRET-TOKEN@feed.example.com/nuget/v3/index.json", "https://feed.example.com/nuget/v3/index.json")]
    [InlineData("https://www.myget.org/F/team/auth/S3CRET-TOKEN/api/v3/index.json", "https://www.myget.org/F/team/auth/***/api/v3/index.json")]
    [InlineData("https://feed.example.com/v3/index.json?code=S3CRET-TOKEN", "https://feed.example.com/v3/index.json")]
    [InlineData(@"C:\ProgramData\Beckhoff\NuGetPackages", @"C:\ProgramData\Beckhoff\NuGetPackages")]
    public void Package_source_urls_are_shown_without_credentials(string configured, string shown)
        => Assert.Equal(shown, HmiPackageInventory.RedactSource(configured));

    [Fact]
    public void Package_sources_read_from_a_config_never_carry_credentials_but_keep_the_location_for_the_ide()
    {
        var root = Path.Combine(_mini.Root, "nuget");
        Directory.CreateDirectory(root);
        var user = Path.Combine(root, "user.config");
        File.WriteAllText(user,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><configuration><packageSources>" +
            "<add key=\"private\" value=\"https://builduser:S3CRET-TOKEN@feed.example.com/nuget/v3/index.json\" />" +
            "</packageSources></configuration>");
        var source = Assert.Single(HmiPackageInventory.ReadSources(root, [user]));
        Assert.DoesNotContain("S3CRET-TOKEN", source.Source, StringComparison.Ordinal);
        Assert.DoesNotContain("S3CRET-TOKEN", System.Text.Json.JsonSerializer.Serialize(source), StringComparison.Ordinal);
        Assert.Contains("S3CRET-TOKEN", source.Location, StringComparison.Ordinal);
    }

    [Fact]
    public void Removing_a_package_lists_the_pages_that_use_its_controls_and_the_packages_that_need_it()
    {
        using var fixture = new CatalogFixture();
        fixture.Write(@"Pages\Main.content",
            "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n" +
            "  <div id=\"Start\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\"></div>\r\n" +
            "</div>\r\n");
        File.WriteAllText(Path.Combine(fixture.Root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.1.0.0", "Beckhoff.TwinCAT.HMI.Framework.nuspec"),
            "<?xml version=\"1.0\"?><package><metadata><id>Beckhoff.TwinCAT.HMI.Framework</id><dependencies><dependency id=\"Fake.Controls\" version=\"2.0.0\" /></dependencies></metadata></package>");
        var workspace = HmiWorkspace.Load(Path.Combine(fixture.ProjectDirectory, "HMI.hmiproj"));

        var usage = HmiPackageUsage.Find(workspace, "Fake.Controls");
        Assert.True(usage.Known);
        var use = Assert.Single(usage.Uses);
        Assert.Equal("Pages/Main.content", use.Page);
        Assert.Equal("Start", use.ControlId);
        Assert.Equal("TcHmi.Controls.Beckhoff.TcHmiButton", use.What);
        Assert.Equal(["Beckhoff.TwinCAT.HMI.Framework 1.0.0"], usage.Dependents);

        var unused = HmiPackageUsage.Find(workspace, "Fake.NotRestored");
        Assert.False(unused.Known);
        Assert.Empty(unused.Uses);
    }
}
