using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Lifecycle;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Lifecycle;

public sealed class HmiItemLifecycleTests : IDisposable
{
    private readonly MiniProject _mini = new();

    public void Dispose() => _mini.Dispose();

    private HmiWorkspace Workspace() => HmiWorkspace.Load(_mini.HmiprojPath);

    private const string DesktopWithRegion =
        "<div id=\"Desktop\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\" data-tchmi-width=\"1366\" data-tchmi-height=\"768\">\r\n" +
        "  <div id=\"MainRegion\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-target-content=\"Pages/Main.content\"></div>\r\n" +
        "  <div id=\"MotorHost\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Motor.usercontrol\"></div>\r\n" +
        "  <div id=\"Speed\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%f%TcHmi.Functions.HMI.Format(%s%PLC1.MAIN.rSpeed%/s%)%/f%\"></div>\r\n" +
        "</div>\r\n";

    [Fact]
    public void Describe_finds_the_files_that_go_with_an_item()
    {
        var project = HmiProject.Load(_mini.HmiprojPath);
        var control = HmiItemLifecycle.Describe(project, "Controls/Motor.usercontrol");
        Assert.Equal(HmiLifecycleKind.UserControl, control.Kind);
        Assert.Equal(["Controls/Motor.usercontrol", "Controls/Motor.usercontrol.json"], control.Files);

        var function = HmiItemLifecycle.Describe(project, "Functions\\Format.ts");
        Assert.Equal(HmiLifecycleKind.Function, function.Kind);
        Assert.Equal(["Functions/Format.function.json"], function.Dependents);
        Assert.Equal(["Functions/Format.js"], function.Generated);
        Assert.Equal("TcHmi.Functions.HMI.Format", function.QualifiedFunctionName);

        Assert.Equal(HmiLifecycleKind.Content, HmiItemLifecycle.Describe(project, "Pages/Main.content").Kind);
        Assert.Equal(HmiLifecycleKind.File, HmiItemLifecycle.Describe(project, "Images/Logo.png").Kind);

        var folder = HmiItemLifecycle.Describe(project, "Controls/");
        Assert.Equal(HmiLifecycleKind.Folder, folder.Kind);
        Assert.Equal(["Controls/Motor.usercontrol", "Controls/Motor.usercontrol.json", "Controls/Valve.usercontrol", "Controls/Valve.usercontrol.json"], folder.Files);
    }

    [Theory]
    [InlineData("Controls/Motor.usercontrol.json", "belongs to its user control")]
    [InlineData("Functions/Format.function.json", "describes a function")]
    [InlineData("Functions/Format.js", "compiled output")]
    [InlineData("Pages/Nothing.content", "neither a file nor a folder")]
    public void Parts_of_an_item_and_missing_paths_are_refused(string url, string message)
    {
        var ex = Assert.Throws<ArgumentException>(() => HmiItemLifecycle.Describe(HmiProject.Load(_mini.HmiprojPath), url));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void An_unused_content_can_be_deleted_and_the_ide_drops_its_registry_entry()
    {
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Pages/Main.content");
        Assert.Empty(plan.Refusals);
        Assert.Empty(plan.References);
        Assert.Equal(["content: Pages/Main.content"], plan.Registry);
    }

    [Fact]
    public void A_content_that_a_region_shows_is_referenced()
    {
        _mini.Write("Desktop.view", DesktopWithRegion);
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Pages/Main.content");
        var reference = Assert.Single(plan.References);
        Assert.Equal("Desktop.view", reference.Page);
        Assert.Equal("MainRegion", reference.ControlId);
        Assert.Equal("data-tchmi-target-content", reference.Where);
    }

    [Fact]
    public void User_control_hosts_and_function_calls_are_references()
    {
        _mini.Write("Desktop.view", DesktopWithRegion);
        var control = HmiItemLifecycle.PlanDelete(Workspace(), "Controls/Motor.usercontrol");
        Assert.Equal("MotorHost", Assert.Single(control.References).ControlId);
        Assert.Equal(["Controls/Motor.usercontrol", "Controls/Motor.usercontrol.json"], control.Files);

        var function = HmiItemLifecycle.PlanDelete(Workspace(), "Functions/Format.ts");
        Assert.Equal("Speed", Assert.Single(function.References).ControlId);
        Assert.Contains("userFunctions: Functions/Format.js", function.Registry);
        Assert.Contains("dependencyFiles: Functions/Format.js", function.Registry);
    }

    [Fact]
    public void References_from_inside_the_deleted_folder_do_not_count()
    {
        _mini.Write("Pages/Main.content",
            "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n" +
            "  <div id=\"Inner\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-target-content=\"Pages/Unlisted.content\"></div>\r\n</div>\r\n");
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Pages");
        Assert.Equal(HmiLifecycleKind.Folder, plan.Item.Kind);
        Assert.Empty(plan.References);
        Assert.Empty(plan.Refusals);
    }

    [Theory]
    [InlineData("Desktop.view", "startup view")]
    [InlineData("Server/ADS/ADS.Config.default.json", "Server/")]
    [InlineData("Server", "Server")]
    [InlineData("Properties", "tchmiconfig.json")]
    [InlineData("packages.config", "never writes")]
    public void The_startup_view_and_never_written_paths_are_refused(string url, string message)
    {
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), url);
        Assert.Contains(plan.Refusals, r => r.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void The_login_page_is_refused()
    {
        _mini.Write("Login.html", "<html></html>");
        var config = Path.Combine(_mini.HmiDirectory, "Properties", "tchmiconfig.json");
        File.WriteAllText(config, File.ReadAllText(config).Replace("\"loginPage\": \"\"", "\"loginPage\": \"Login.html\""));
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Login.html");
        Assert.Contains(plan.Refusals, r => r.Contains("login page", StringComparison.Ordinal));
    }

    [Fact]
    public void Scripts_that_name_a_page_are_reported()
    {
        _mini.Write("Scripts/Esm.ts", "export function go() { navigate(\"Pages/Main.content\"); }\n");
        var plan = HmiItemLifecycle.PlanDelete(Workspace(), "Pages/Main.content");
        var mention = Assert.Single(plan.References);
        Assert.Equal("Scripts/Esm.ts", mention.Page);
        Assert.Equal("script text", mention.Where);
        Assert.Equal(1, mention.Line);
    }

    [Fact]
    public void Rename_plans_the_reference_rewrites_and_reports_what_it_cannot_rewrite()
    {
        _mini.Write("Desktop.view", DesktopWithRegion.Replace("</div>\r\n</div>", "</div>\r\n  <div id=\"Old\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-target-content=\"X/Pages/Main.content\"></div>\r\n</div>"));
        _mini.Write("Scripts/Esm.ts", "export const page = 'Pages/Main.content';\n");
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Pages/Main.content", "Pages/Machine/Motors.content", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.False(plan.SameFolder);
        Assert.False(plan.ChangesStartupView);
        var edit = Assert.Single(plan.Edits);
        Assert.Equal("Desktop.view", edit.Page);
        Assert.Equal(1, edit.Rewritten);
        // The longer path ends in the old URL at a '/' boundary, which the reference search counts; the script is not rewritten.
        Assert.Equal(2, plan.Leftovers.Count);
        Assert.Contains(plan.Leftovers, l => l.ControlId == "Old");
        Assert.Contains(plan.Leftovers, l => l.Page == "Scripts/Esm.ts");
    }

    [Fact]
    public void Renaming_the_startup_view_in_its_folder_sets_the_new_startup_view()
    {
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Desktop.view", "Main.view", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.True(plan.SameFolder);
        Assert.True(plan.ChangesStartupView);
    }

    [Fact]
    public void A_user_control_rename_takes_its_json_along()
    {
        var plan = HmiItemLifecycle.PlanRename(Workspace(), "Controls/Motor.usercontrol", "Controls/Drive.usercontrol", updateReferences: true);
        Assert.Empty(plan.Refusals);
        Assert.Equal(["Controls/Drive.usercontrol.json"], plan.NewDependents);
    }

    [Theory]
    [InlineData("Pages/Main.content", "Pages/Unlisted.content", "already exists")]
    [InlineData("Pages/Main.content", "Pages/Missing.content", ".hmiproj already lists")]
    [InlineData("Pages/Main.content", "Pages/Main.view", "keep the extension")]
    [InlineData("Pages/Main.content", "Pages/1Main.content", "not a usable page name")]
    [InlineData("Pages/Main.content", "Pages/main.content", "only upper and lower case")]
    [InlineData("Pages/Main.content", "Server/Main.content", "Server/")]
    [InlineData("Scripts/Esm.ts", "Scripts/Other.ts", "renames views, contents, user controls, functions")]
    [InlineData("Pages/Main.content", "Main.content", "project root")]
    [InlineData("Fonts/Fonts.css", "Fonts/Other.css", "not an HTML page or an image")]
    [InlineData("Themes/Base/Style.css", "Themes/Base/Other.css", "not an HTML page or an image")]
    [InlineData("Functions/Format.ts", "Functions/Format-Speed.ts", "not a usable function name")]
    [InlineData("Functions/Format.ts", "Functions/Stale.ts", "already exists")]
    public void Rename_targets_are_checked(string from, string to, string message)
    {
        var plan = HmiItemLifecycle.PlanRename(Workspace(), from, to, updateReferences: true);
        Assert.Contains(plan.Refusals, r => r.Contains(message, StringComparison.Ordinal));
    }
}
