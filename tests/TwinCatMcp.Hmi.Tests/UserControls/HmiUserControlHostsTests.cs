using System.Text.Json;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.Tests.Authoring;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.UserControls;

namespace TwinCatMcp.Hmi.Tests.UserControls;

/// <summary>Hosts that pass removed parameters, and schema problems compared per parameter (set_hmi_usercontrol_parameters).</summary>
public sealed class HmiUserControlHostsTests
{
    private static Dictionary<string, HmiMarkupDocument> PageWithHost(string attributes) => new()
    {
        ["Pages/P.content"] = HmiMarkupDocument.Parse(
            "<div id=\"P\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n" +
            $"<div id=\"A\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Motor.usercontrol\" {attributes}></div>\r\n" +
            "</div>"),
    };

    [Fact]
    public void Removed_parameters_on_hosts_are_reported_without_the_catalog()
    {
        var edit = HmiUserControlConfigEditor.Apply(HmiAddUserControlTests.MotorJson, [], ["Running"]);
        var removed = edit.Removed.Select(r => r.AttributeName).ToList();
        var host = Assert.Single(HmiUserControlAnalysis.Hosts(PageWithHost("data-tchmi-speed=\"1\" data-tchmi-running=\"True\""),
            "Controls/Motor.usercontrol", edit.After, isHostAttribute: null, removed));
        Assert.Equal(["data-tchmi-running"], host.Removed);
        Assert.Empty(host.Unknown);
        Assert.True(host.Passed.ContainsKey("data-tchmi-speed"));
    }

    [Fact]
    public void Removed_mode_parameter_on_hosts_is_reported()
    {
        var json = HmiUserControlConfigEditor.Apply(HmiAddUserControlTests.MotorJson,
            [JsonDocument.Parse("""{"name":"RunMode","type":"String","attributeName":"data-tchmi-run-mode"}""").RootElement], []).Text;
        var edit = HmiUserControlConfigEditor.Apply(json, [], ["RunMode"]);
        var host = Assert.Single(HmiUserControlAnalysis.Hosts(PageWithHost("data-tchmi-speed=\"1\" data-tchmi-run-mode=\"Auto\""),
            "Controls/Motor.usercontrol", edit.After, a => a is "data-tchmi-left" or "data-tchmi-width", edit.Removed.Select(r => r.AttributeName).ToList()));
        Assert.Equal(["data-tchmi-run-mode"], host.Removed);
    }

    [Fact]
    public void Removing_a_parameter_does_not_turn_an_old_schema_problem_into_a_new_one()
    {
        using var fixture = new CatalogFixture();
        var packages = HmiPackages.Read(fixture.ProjectDirectory);
        const string text = """
            {
              "parameters": [
                { "name": "data-tchmi-caption", "displayName": "Caption", "visible": true, "type": "tchmi:general#/definitions/String", "category": "", "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Caption" },
                { "name": "data-tchmi-speed", "displayName": "Speed", "visible": true, "type": "tchmi:general#/definitions/Number", "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Speed" }
              ]
            }
            """;
        var edited = HmiUserControlConfigEditor.Apply(text, [], ["Caption"]).Text;
        var comparison = HmiFrameworkSchemas.Compare(text, edited, packages, HmiFrameworkSchemas.UserControlConfig);
        Assert.NotNull(comparison.After.SchemaPath);
        Assert.Single(comparison.Before.Errors); // the old problem: the speed parameter has no category
        Assert.Single(comparison.After.Errors);  // the same problem, now at index 0
        Assert.Empty(comparison.Added);
    }

    [Fact]
    public void A_problem_the_edit_adds_is_still_new()
    {
        using var fixture = new CatalogFixture();
        var packages = HmiPackages.Read(fixture.ProjectDirectory);
        const string before = """{ "parameters": [ { "name": "data-tchmi-speed", "displayName": "Speed", "visible": true, "type": "tchmi:general#/definitions/Number", "category": "", "readOnly": false, "bindable": true, "heritable": true, "propertyName": "Speed" } ] }""";
        var after = before.Replace("\"category\": \"\", ", "", StringComparison.Ordinal);
        var comparison = HmiFrameworkSchemas.Compare(before, after, packages, HmiFrameworkSchemas.UserControlConfig);
        Assert.Empty(comparison.Before.Errors);
        Assert.Contains(comparison.Added, e => e.Contains("category", StringComparison.Ordinal));
    }

    [Fact]
    public void Schema_problems_are_keyed_by_the_items_name()
    {
        using var document = JsonDocument.Parse("""{ "parameters": [ { "name": "data-tchmi-a" }, { "name": "data-tchmi-b" } ] }""");
        Assert.Equal("$.parameters[name=data-tchmi-b]: missing required property \"category\"",
            HmiFrameworkSchemas.Identify("$.parameters[1]: missing required property \"category\"", document.RootElement));
        Assert.Equal("$.parameters[7]: x", HmiFrameworkSchemas.Identify("$.parameters[7]: x", document.RootElement));
    }
}
