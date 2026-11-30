using System.Text.Json;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.UserControls;

namespace TwinCatMcp.Hmi.Tests.Authoring;

/// <summary>add_usercontrol, host parameter edits, and the user control checks of the validator.</summary>
public sealed class HmiAddUserControlTests : IDisposable
{
    internal const string MotorJson = """
        {
          "parameters": [
            { "name": "data-tchmi-caption", "displayName": "Caption", "visible": true, "type": "tchmi:general#/definitions/String", "category": "Common", "description": "", "defaultValue": "MOTOR", "requiredOnCompile": false, "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Caption", "propertySetterName": "setCaption", "propertyGetterName": "getCaption", "refTo": "" },
            { "name": "data-tchmi-speed", "displayName": "Speed", "visible": true, "type": "tchmi:general#/definitions/Number", "category": "Common", "description": "", "requiredOnCompile": true, "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Speed", "propertySetterName": "setSpeed", "propertyGetterName": "getSpeed", "refTo": "" },
            { "name": "data-tchmi-running", "displayName": "Running", "visible": true, "type": "tchmi:general#/definitions/Boolean", "category": "Common", "description": "", "requiredOnCompile": false, "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Running", "propertySetterName": "setRunning", "propertyGetterName": "getRunning", "refTo": "" }
          ]
        }
        """;

    internal const string MotorMarkup =
        "<div id=\"Motor\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\" data-tchmi-top=\"0\" data-tchmi-left=\"0\" data-tchmi-width=\"100\" data-tchmi-height=\"100\" data-tchmi-width-unit=\"%\" data-tchmi-height-unit=\"%\" data-tchmi-creator-viewport-width=\"200\" data-tchmi-creator-viewport-height=\"80\">\r\n\r\n" +
        "<div id=\"tbCaption\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\" data-tchmi-text=\"%pp%Caption%/pp% %pp%Sped%/pp%\">\r\n\r\n</div>\r\n\r\n</div>\r\n";

    private readonly CatalogFixture _fixture = new();
    private readonly HmiControlCatalog _catalog;

    public HmiAddUserControlTests()
    {
        _fixture.Write("Controls/Motor.usercontrol", MotorMarkup);
        _fixture.Write("Controls/Motor.usercontrol.json", MotorJson);
        _catalog = HmiControlCatalog.Load(_fixture.ProjectDirectory);
    }

    public void Dispose() => _fixture.Dispose();

    private HmiPageEditContext Context(IReadOnlySet<string>? registered = null, HmiUserControlUsage? usage = null) => new()
    {
        Describe = t => _catalog.Describe(t),
        EnumValues = r => _catalog.ResolveType(r).EnumValues,
        UserControls = new HmiUserControlPlacement("Pages/Motors.content",
            registered ?? new HashSet<string>(["Controls/Motor.usercontrol"], StringComparer.OrdinalIgnoreCase),
            ["Controls/Motor.usercontrol", "Controls/Lamp.usercontrol"], _ => usage),
    };

    private static HmiPageEditResult Apply(HmiPageEditContext context, string json, string? text = null)
    {
        using var document = JsonDocument.Parse(json);
        return new HmiPageEditor(context).Apply(text ?? HmiPageEditorTests.Page, [.. document.RootElement.EnumerateArray().Select(e => e.Clone())]);
    }

    [Fact]
    public void An_attribute_the_host_does_not_declare_can_be_removed_under_strict_validation()
    {
        // set_hmi_usercontrol_parameters updateHosts removes stray parameter attributes this way.
        var placed = Apply(Context(), """[{"op":"add_usercontrol","id":"Motor_1","userControl":"Controls/Motor.usercontrol","left":300,"top":10,"parameters":{"Speed":1}}]""").Text;
        var stray = placed.Replace("data-tchmi-speed=\"1\"", "data-tchmi-speed=\"1\" data-tchmi-sped=\"2\"", StringComparison.Ordinal);
        Assert.Throws<HmiEditException>(() => Apply(Context(), """[{"op":"set","id":"Motor_1","attributes":{"data-tchmi-sped":"3"}}]""", stray));
        var removed = Apply(Context(), """[{"op":"set","id":"Motor_1","attributes":{"data-tchmi-sped":null}}]""", stray);
        Assert.Equal(placed, removed.Text);
        // A null value is reported as a removal, not as "set" (set_hmi_usercontrol_parameters' host changes read it).
        Assert.Equal(["remove data-tchmi-sped from 'Motor_1'"], removed.Changes);
    }

    [Fact]
    public void A_user_control_is_placed_as_the_designer_writes_a_host()
    {
        var result = Apply(Context(), """[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","left":300,"top":10,"parameters":{"Speed":"%s%PLC1.MAIN.rSpeed%/s%","running":true}}]""");
        const string host =
            "<div id=\"Motor_1\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-caption=\"MOTOR\" data-tchmi-height=\"80\" data-tchmi-height-unit=\"px\" " +
            "data-tchmi-left=\"300\" data-tchmi-left-unit=\"px\" data-tchmi-running=\"True\" data-tchmi-speed=\"%s%PLC1.MAIN.rSpeed%/s%\" " +
            "data-tchmi-target-user-control=\"Controls/Motor.usercontrol\" data-tchmi-top=\"10\" data-tchmi-top-unit=\"px\" data-tchmi-width=\"200\" data-tchmi-width-unit=\"px\">\r\n\r\n</div>";
        var page = HmiPageEditorTests.Page;
        var stop = HmiMarkupDocument.Parse(page).FindById("btnStop")!.Span.End;
        Assert.Equal(page[..stop] + "\r\n\r\n" + host + page[stop..], result.Text);
        Assert.Equal(["add user control Controls/Motor.usercontrol as 'Motor_1' to 'Motors' with 3 parameter value(s)"], result.Changes);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void The_size_follows_the_other_instances()
    {
        var result = Apply(Context(usage: new HmiUserControlUsage("Controls/Motor.usercontrol", 3, new HmiSize(120, 40), 3)),
            """[{"op":"add_usercontrol","userControl":"Controls\\Motor","id":"motor2","parameters":{"Speed":0}}]""");
        var host = HmiMarkupDocument.Parse(result.Text).FindById("motor2")!;
        Assert.Equal("120", host.GetValue("width"));
        Assert.Equal("40", host.GetValue("height"));
        Assert.Equal("0", host.GetValue("speed"));
    }

    [Theory]
    [InlineData("""{"Sped":1,"Speed":1}""", "'Sped' is not a parameter of Motor (did you mean Speed?)")]
    [InlineData("""{"Caption":"M1"}""", "parameter Speed is required (requiredOnCompile) and has no value")]
    [InlineData("""{"Speed":"fast"}""", "'data-tchmi-speed' is a number")]
    [InlineData("""{"Speed":1,"Running":"maybe"}""", "is a boolean")]
    public void Parameters_are_checked_against_the_usercontrol_json(string parameters, string expected)
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply(Context(), $$"""[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","parameters":{{parameters}}}]"""));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Parameters of Motor: Caption (String), Speed (Number, required), Running (Boolean)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_user_control_gets_the_closest_names()
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply(Context(), """[{"op":"add_usercontrol","userControl":"Controls/Motr.usercontrol"}]"""));
        Assert.Contains("did you mean Controls/Motor.usercontrol?", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unregistered_user_control_is_placed_with_a_warning()
    {
        var result = Apply(Context(registered: new HashSet<string>()), """[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","parameters":{"Speed":1}}]""");
        Assert.Contains(result.Warnings, w => w.Contains("not in tchmiconfig.json userControls", StringComparison.Ordinal));
    }

    [Fact]
    public void A_user_control_cannot_contain_itself()
    {
        var context = Context();
        var self = new HmiPageEditContext
        {
            Describe = context.Describe,
            UserControls = context.UserControls! with { PageUrl = "Controls/Motor.usercontrol" },
        };
        var ex = Assert.Throws<HmiEditException>(() => Apply(self, """[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","parameters":{"Speed":1}}]""", MotorMarkup));
        Assert.Contains("inside itself", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_add_operation_points_to_add_usercontrol()
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply(Context(), """[{"op":"add","type":"Controls/Motor.usercontrol"}]"""));
        Assert.Contains("\"op\":\"add_usercontrol\"", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Set_on_a_host_takes_parameter_names_and_checks_their_types()
    {
        var placed = Apply(Context(), """[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","parameters":{"Speed":1}}]""").Text;
        var set = Apply(Context(), """[{"op":"set","id":"Motor_1","attributes":{"Caption":"M2","Speed":null}}]""", placed);
        var host = HmiMarkupDocument.Parse(set.Text).FindById("Motor_1")!;
        Assert.Equal("M2", host.GetValue("caption"));
        Assert.Null(host.GetAttribute("data-tchmi-speed"));
        Assert.Throws<HmiEditException>(() => Apply(Context(), """[{"op":"set","id":"Motor_1","attributes":{"Running":"maybe"}}]""", placed));
    }

    [Fact]
    public void The_validator_reports_unknown_and_missing_parameters_on_hosts()
    {
        _fixture.Write("Pages/Motors.content",
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n" +
            "<div id=\"Motor_1\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Motor.usercontrol\" data-tchmi-sped=\"1\" data-tchmi-left=\"0\">\r\n\r\n</div>\r\n\r\n</div>\r\n");
        var issues = HmiPageValidator.Validate(HmiWorkspace.Load(Path.Combine(_fixture.ProjectDirectory, "HMI.hmiproj")), ["Pages/Motors.content", "Controls/Motor.usercontrol"], includeProject: false);
        var unknown = Assert.Single(issues, i => i.Code == "UNKNOWN_PARAMETER" && i.ControlId == "Motor_1");
        Assert.Contains("Did you mean Speed?", unknown.Message, StringComparison.Ordinal);
        Assert.Single(issues, i => i.Code == "REQUIRED_PARAMETER_MISSING" && i.Message.Contains("data-tchmi-speed", StringComparison.Ordinal));
        // %pp%Sped%/pp% inside the user control is an undeclared parameter.
        Assert.Single(issues, i => i.Code == "UNKNOWN_PARAMETER" && i.Path == "Controls/Motor.usercontrol" && i.Message.Contains("Sped", StringComparison.Ordinal));
    }

    [Fact]
    public void Analysis_lists_undeclared_references_and_host_problems()
    {
        var parameters = HmiUserControlConfigEditor.ReadParameters(MotorJson);
        var undeclared = Assert.Single(HmiUserControlAnalysis.Undeclared(HmiMarkupDocument.Parse(MotorMarkup), parameters));
        Assert.Equal("Sped", undeclared.Name);
        Assert.Equal("tbCaption", undeclared.ControlId);

        var page = HmiMarkupDocument.Parse(
            "<div id=\"P\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n" +
            "<div id=\"A\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls\\Motor.usercontrol\" data-tchmi-speed=\"1\" data-tchmi-old=\"x\" data-tchmi-left=\"5\"></div>\r\n" +
            "<div id=\"B\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Other.usercontrol\"></div>\r\n" +
            "<div id=\"C\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Motor.usercontrol\"></div>\r\n" +
            "</div>");
        var hosts = HmiUserControlAnalysis.Hosts(new Dictionary<string, HmiMarkupDocument> { ["Pages/P.content"] = page }, "Controls/Motor.usercontrol", parameters,
            a => a is "data-tchmi-left" or "data-tchmi-width");
        Assert.Equal(["A", "C"], hosts.Select(h => h.HostId));
        Assert.Equal(["data-tchmi-old"], hosts[0].Unknown);
        Assert.Empty(hosts[0].MissingRequired);
        Assert.Equal(["data-tchmi-speed"], hosts[1].MissingRequired);
    }
}
