using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.Preview;

/// <summary>The generated entry pages of the scratch previews (runtime and designer look).</summary>
public sealed class HmiPreviewPageGeneratorTests
{
    private const string Engineering = """
        <!DOCTYPE html>
        <html><head>
        <script>
        	 TCHMI_CONSOLE_LOG_LEVEL  = 2;
        </script>
        <script>
        		TCHMI_ENGINEERING = true;
        		TCHMI_DESIGNER = true;
        </script>
        <script type="importmap">
        { "imports": { "Beckhoff.TwinCAT.HMI.Framework": "./Beckhoff.TwinCAT.HMI.Framework/index.esm.js" } }
        </script>

        <script src="/Beckhoff.TwinCAT.HMI.Framework/Lib/jquery.min.js" defer=""></script>
        <script src="/Beckhoff.TwinCAT.HMI.Framework/dist/Main.js" type="module"></script>
        <script src="/Functions/Format.js" defer=""></script>
        </head>
        <body class="tchmi-body-designer"><div id="Old"></div></body></html>
        """;

    private const string Template = """
        -- Designer --
        <html class="tchmi-html-designer"><head><title>{{TITLE}}</title>
        <script>TCHMI_DESIGNER = true; TCHMI_CONFIG_OVERRIDE = { "port": {{SERVER_PORT}} };</script>
        {{GLOBAL_JS_INCLUDES}}
        </head><body>{{VIEWLEVEL}}</body></html>
        -- /Designer --

        -- LiveView_and_Build --
        <html class="tchmi-html-runtime"><head><title>{{TITLE}}</title>
          <link rel="manifest" crossorigin="use-credentials" href="Properties/tchmimanifest.json">
          <link rel="icon" href="Images/Favicon.ico">
        {{GLOBAL_JS_INCLUDES}}
        </head><body>{{VIEWLEVEL}}</body></html>
        -- /LiveView_and_Build --
        """;

    private static HmiPreviewPageRequest Request(string url, HmiPreviewLook look, string markup = "<div id=\"X\"></div>") => new(
        "Demo & Co", url, markup, 800, 600, look, HmiPreviewPageGenerator.ExtractGlobalIncludes(Engineering),
        [("Functions/Format.js", "JavaScript"), ("Functions/Module Two.js", "EsModule")], Template, 61000);

    [Fact]
    public void Includes_are_the_import_map_and_external_scripts_only()
    {
        var includes = HmiPreviewPageGenerator.ExtractGlobalIncludes(Engineering);
        Assert.StartsWith("<script type=\"importmap\">", includes);
        Assert.Contains("<script src=\"/Beckhoff.TwinCAT.HMI.Framework/dist/Main.js\" type=\"module\"></script>", includes);
        Assert.DoesNotContain("TCHMI_DESIGNER", includes);
        Assert.DoesNotContain("Old", includes);
        Assert.Equal(["Beckhoff.TwinCAT.HMI.Framework/Lib/jquery.min.js", "Beckhoff.TwinCAT.HMI.Framework/dist/Main.js", "Functions/Format.js"],
            HmiPreviewPageGenerator.ScriptSources(includes).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Runtime_look_of_a_content_loads_a_host_view_with_a_region()
    {
        var request = Request("Pages/Motors.content", HmiPreviewLook.Runtime);
        var page = HmiPreviewPageGenerator.Generate(request);
        Assert.Contains("<html class=\"tchmi-html-runtime\">", page);
        Assert.Contains("<title>Demo &amp; Co</title>", page);
        Assert.DoesNotContain("rel=\"manifest\"", page);
        Assert.DoesNotContain("TCHMI_DESIGNER", page);
        // Project scripts not in engineering.html are added (escaped), the ones there are not repeated.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "Functions/Format\\.js"));
        Assert.Contains("<script src=\"/Functions/Module%20Two.js\" type=\"module\"></script>", page);
        Assert.Contains("var target = \"mcp-preview-host-Pages_Motors_content.view\";", page);
        Assert.Contains("TcHmi.View.load(target)", page);

        Assert.Equal("mcp-preview-runtime-Pages_Motors_content.html", HmiPreviewPageGenerator.FileName("Pages/Motors.content", HmiPreviewLook.Runtime));
        Assert.Equal("mcp-preview-host-Pages_Motors_content.view", HmiPreviewPageGenerator.HostViewFileName("Pages/Motors.content"));
        Assert.Null(HmiPreviewPageGenerator.HostViewFileName("Desktop.view"));
        Assert.True(HmiPreviewPageGenerator.IsGeneratedFileName("mcp-preview-host-Pages_Motors_content.view"));
        Assert.False(HmiPreviewPageGenerator.IsGeneratedFileName("Pages.view"));

        Assert.Equal("<div id=\"McpPreviewView\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\" data-tchmi-top=\"0\" data-tchmi-left=\"0\" data-tchmi-width=\"800\" data-tchmi-height=\"600\">\n" +
                     "<div id=\"McpPreviewRegion\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiRegion\" data-tchmi-left=\"0\" data-tchmi-top=\"0\" data-tchmi-width=\"800\" data-tchmi-height=\"600\" data-tchmi-target-content=\"Pages/Motors.content\"></div>\n</div>",
            HmiPreviewPageGenerator.ViewLevel(request));
    }

    [Fact]
    public void A_user_control_is_hosted_and_a_view_is_loaded_itself()
    {
        Assert.Contains("data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\"", HmiPreviewPageGenerator.ViewLevel(Request("Controls/Motor.usercontrol", HmiPreviewLook.Runtime)));
        Assert.Contains("data-tchmi-target-user-control=\"Controls/Motor.usercontrol\"", HmiPreviewPageGenerator.ViewLevel(Request("Controls/Motor.usercontrol", HmiPreviewLook.Runtime)));
        var view = HmiPreviewPageGenerator.Generate(Request("Overview.view", HmiPreviewLook.Runtime, "<div id=\"Overview\"></div>"));
        Assert.Contains("<body><div id=\"Overview\"></div>", view);
        Assert.Contains("var target = \"Overview.view\";", view);
    }

    [Fact]
    public void Designer_look_targets_the_page_and_points_the_socket_at_the_server()
    {
        var page = HmiPreviewPageGenerator.Generate(Request("Pages/Motors.content", HmiPreviewLook.Designer, "<div id=\"Motors\"></div>"));
        Assert.Contains("<html class=\"tchmi-html-designer\">", page);
        Assert.Contains("<script>TCHMI_TARGET_PARTIAL = \"Pages/Motors.content\";</script>", page);
        Assert.Contains("\"port\": 61000", page);
        Assert.Contains("<body><div id=\"Motors\"></div></body>", page);
        Assert.DoesNotContain("TcHmi.View.load", page);
        // A URL that tries to close the script is escaped.
        Assert.DoesNotContain("x</script>", HmiPreviewPageGenerator.RuntimeLoader("x</script>.view"));
    }

    [Fact]
    public void Without_a_project_template_the_built_in_one_is_used()
    {
        var page = HmiPreviewPageGenerator.Generate(Request("Overview.view", HmiPreviewLook.Runtime) with { Template = "no sections" });
        Assert.Contains("<html lang=\"en\" class=\"tchmi-html-runtime\">", page);
        Assert.Equal("a", HmiPreviewPageGenerator.TemplateSection("-- S --\na\n-- /S --", "S"));
        Assert.Null(HmiPreviewPageGenerator.TemplateSection("x", "S"));
    }
}
