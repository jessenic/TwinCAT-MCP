using System.Text.Json;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.UserControls;

namespace TwinCatMcp.Hmi.Tests.UserControls;

/// <summary>Golden tests of user control parameter edits: only the named parameters change, in the designer's format.</summary>
public sealed class HmiUserControlConfigEditorTests
{
    /// <summary>What TE2000's user control template writes (UserControl_Hmi\UserControl.usercontrol.json).</summary>
    private const string Template = "{\r\n  \"$schema\": \"../Packages/Beckhoff.TwinCAT.HMI.Framework.1.0.0/runtimes/native1.12-tchmi/Schema/UserControlConfig.Schema.json\",\r\n  \"parameters\": []\r\n}";

    /// <summary>A file as the designer writes it after two parameters were added in the user control editor.</summary>
    private static readonly string Designer = string.Join("\r\n",
        "{",
        "  \"parameters\": [",
        "    {",
        "      \"name\": \"data-tchmi-caption\",",
        "      \"displayName\": \"Caption\",",
        "      \"visible\": true,",
        "      \"type\": \"tchmi:general#/definitions/String\",",
        "      \"category\": \"Common\",",
        "      \"description\": \"\",",
        "      \"defaultValue\": \"MOTOR é\",",
        "      \"requiredOnCompile\": false,",
        "      \"readOnly\": false,",
        "      \"bindable\": true,",
        "      \"heritable\": true,",
        "      \"propertyName\": \"Caption\",",
        "      \"propertySetterName\": \"setCaption\",",
        "      \"propertyGetterName\": \"getCaption\",",
        "      \"refTo\": \"\"",
        "    },",
        "    {",
        "      \"name\": \"data-tchmi-textfontsize\",",
        "      \"displayName\": \"TextFontSize\",",
        "      \"visible\": true,",
        "      \"type\": \"tchmi:general#/definitions/Number\",",
        "      \"category\": \"Text\",",
        "      \"description\": \"\",",
        "      \"defaultValue\": 10.0,",
        "      \"requiredOnCompile\": false,",
        "      \"readOnly\": false,",
        "      \"bindable\": true,",
        "      \"heritable\": true,",
        "      \"propertyName\": \"TextFontSize\",",
        "      \"propertySetterName\": \"setTextFontSize\",",
        "      \"propertyGetterName\": \"getTextFontSize\",",
        "      \"refTo\": \"\"",
        "    }",
        "  ],",
        "  \"virtualRights\": [],",
        "  \"description\": \"A motor.\"",
        "}");

    private static JsonElement[] Items(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone())];

    private static HmiParameterEditResult Apply(string text, string upsert = "[]", string[]? remove = null, Func<string, bool>? host = null)
        => HmiUserControlConfigEditor.Apply(text, Items(upsert), remove ?? [], host);

    [Fact]
    public void A_parameter_added_to_the_template_is_written_like_the_designer_does()
    {
        var result = Apply(Template, """[{"name":"Speed","type":"Number","defaultValue":0}]""");
        Assert.Equal(
            "{\r\n" +
            "  \"$schema\": \"../Packages/Beckhoff.TwinCAT.HMI.Framework.1.0.0/runtimes/native1.12-tchmi/Schema/UserControlConfig.Schema.json\",\r\n" +
            "  \"parameters\": [\r\n" +
            "    {\r\n" +
            "      \"name\": \"data-tchmi-speed\",\r\n" +
            "      \"displayName\": \"Speed\",\r\n" +
            "      \"visible\": true,\r\n" +
            "      \"type\": \"tchmi:general#/definitions/Number\",\r\n" +
            "      \"category\": \"Common\",\r\n" +
            "      \"description\": \"\",\r\n" +
            "      \"defaultValue\": 0,\r\n" +
            "      \"requiredOnCompile\": false,\r\n" +
            "      \"readOnly\": false,\r\n" +
            "      \"bindable\": true,\r\n" +
            "      \"heritable\": true,\r\n" +
            "      \"propertyName\": \"Speed\",\r\n" +
            "      \"propertySetterName\": \"setSpeed\",\r\n" +
            "      \"propertyGetterName\": \"getSpeed\",\r\n" +
            "      \"refTo\": \"\"\r\n" +
            "    }\r\n" +
            "  ]\r\n" +
            "}",
            result.Text);
        Assert.Equal(["add parameter Speed (data-tchmi-speed, tchmi:general#/definitions/Number)"], result.Changes);
        Assert.Equal("data-tchmi-speed", Assert.Single(result.Added).AttributeName);
    }

    [Fact]
    public void A_second_parameter_goes_after_the_last_one_and_nothing_else_changes()
    {
        var result = Apply(Designer, """[{"name":"Running","type":"BOOL","required":true,"description":"Motor runs."}]""");
        var expectedTail = string.Join("\r\n",
            "      \"refTo\": \"\"",
            "    },",
            "    {",
            "      \"name\": \"data-tchmi-running\",",
            "      \"displayName\": \"Running\",",
            "      \"visible\": true,",
            "      \"type\": \"tchmi:general#/definitions/BOOL\",",
            "      \"category\": \"Common\",",
            "      \"description\": \"Motor runs.\",",
            "      \"requiredOnCompile\": true,",
            "      \"readOnly\": false,",
            "      \"bindable\": true,",
            "      \"heritable\": true,",
            "      \"propertyName\": \"Running\",",
            "      \"propertySetterName\": \"setRunning\",",
            "      \"propertyGetterName\": \"getRunning\",",
            "      \"refTo\": \"\"",
            "    }",
            "  ],",
            "  \"virtualRights\": [],",
            "  \"description\": \"A motor.\"",
            "}");
        var cut = Designer.LastIndexOf("      \"refTo\": \"\"", StringComparison.Ordinal);
        Assert.Equal(Designer[..cut] + expectedTail, result.Text);
        Assert.True(Assert.Single(result.Added).RequiredOnCompile);
    }

    [Fact]
    public void Changing_a_parameter_replaces_only_its_values_in_place()
    {
        var result = Apply(Designer, """[{"name":"textfontsize","type":"INT","description":"Font size in px."}]""");
        var expected = Designer
            .Replace("      \"type\": \"tchmi:general#/definitions/Number\",", "      \"type\": \"tchmi:general#/definitions/INT\",", StringComparison.Ordinal)
            .Replace("      \"category\": \"Text\",\r\n      \"description\": \"\",", "      \"category\": \"Text\",\r\n      \"description\": \"Font size in px.\",", StringComparison.Ordinal);
        Assert.Equal(expected, result.Text);
        Assert.Equal("TextFontSize", Assert.Single(result.Retyped).Name);
        Assert.Contains("10.0", result.Text, StringComparison.Ordinal); // number spelling kept
        Assert.Contains("MOTOR é", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_member_is_appended_to_the_parameter_and_null_removes_a_default()
    {
        var added = Apply(Designer, """[{"name":"Caption","themeable":"None"}]""");
        Assert.Contains("      \"refTo\": \"\",\r\n      \"themeable\": \"None\"\r\n    },", added.Text, StringComparison.Ordinal);
        var cleared = Apply(Designer, """[{"name":"Caption","defaultValue":null}]""");
        Assert.DoesNotContain("MOTOR", cleared.Text, StringComparison.Ordinal);
        Assert.Contains("      \"description\": \"\",\r\n      \"requiredOnCompile\": false,", cleared.Text, StringComparison.Ordinal);
        Assert.Null(HmiUserControlConfigEditor.ReadParameters(cleared.Text)[0].DefaultValueJson);
    }

    [Theory]
    [InlineData("Caption")]
    [InlineData("TextFontSize")]
    public void Removing_a_parameter_takes_its_separator_with_it(string name)
    {
        var result = Apply(Designer, remove: [name]);
        var remaining = Assert.Single(HmiUserControlConfigEditor.ReadParameters(result.Text));
        Assert.NotEqual(name, remaining.Name);
        using var document = JsonDocument.Parse(result.Text); // still valid JSON, no dangling comma
        Assert.Equal(name, Assert.Single(result.Removed).Name);
        Assert.EndsWith("    }\r\n  ],\r\n  \"virtualRights\": [],\r\n  \"description\": \"A motor.\"\r\n}", result.Text, StringComparison.Ordinal);
        Assert.StartsWith("{\r\n  \"parameters\": [\r\n    {\r\n", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Removing_the_last_parameter_leaves_an_empty_list()
    {
        var one = Apply(Template, """[{"name":"Speed","type":"Number"}]""").Text;
        Assert.Equal(Template, Apply(one, remove: ["Speed"]).Text);
    }

    [Fact]
    public void Lf_files_stay_lf()
    {
        var lf = Designer.Replace("\r\n", "\n", StringComparison.Ordinal);
        var result = Apply(lf, """[{"name":"Speed","type":"Number"}]""");
        Assert.DoesNotContain("\r", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[{"name":"Speed"}]""", "needs \"type\"")]
    [InlineData("""[{"name":"2Speed","type":"Number"}]""", "not a usable parameter name")]
    [InlineData("""[{"name":"Speed","type":"Number","colour":"red"}]""", "unknown field(s) colour")]
    [InlineData("""[{"name":"Font Size","type":"Number"}]""", "not a usable parameter name")]
    [InlineData("""[{"name":"Caption","attributeName":"data-tchmi-title"}]""", "renaming a parameter")]
    [InlineData("""[{"name":"Speed","type":"Number","visible":"yes"}]""", "must be true or false")]
    public void Bad_requests_are_refused_with_the_reason(string upsert, string expected)
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply(Designer, upsert));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_parameter_cannot_take_a_host_attribute_or_collide_with_another()
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply(Template, """[{"name":"Width","type":"Number"}]""", host: a => a == "data-tchmi-width"));
        Assert.Contains("TcHmiUserControlHost", ex.Message, StringComparison.Ordinal);
        var clash = Assert.Throws<HmiEditException>(() => Apply(Designer, """[{"name":"Size","type":"Number","attributeName":"data-tchmi-text-font-size"}]"""));
        Assert.Contains("collides", clash.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_names_to_remove_are_refused()
        => Assert.Contains("Parameters: Caption, TextFontSize", Assert.Throws<HmiEditException>(() => Apply(Designer, remove: ["Speed"])).Message, StringComparison.Ordinal);

    [Fact]
    public void Edits_keep_the_file_valid_against_the_schema()
    {
        using var fixture = new CatalogFixture();
        var packages = HmiPackages.Read(fixture.ProjectDirectory);
        Assert.True(HmiFrameworkSchemas.Check(Designer, packages, HmiFrameworkSchemas.UserControlConfig).IsValid);
        var result = Apply(Designer, """[{"name":"Speed","type":"REAL","defaultValue":1.5,"themeable":"None"},{"name":"Caption","category":"Labels"}]""", ["TextFontSize"]);
        var check = HmiFrameworkSchemas.Check(result.Text, packages, HmiFrameworkSchemas.UserControlConfig);
        Assert.True(check.IsValid, string.Join("; ", check.Errors));
        var empty = Apply(Template, """[{"name":"Speed","type":"Number"}]""");
        Assert.True(HmiFrameworkSchemas.Check(empty.Text, packages, HmiFrameworkSchemas.UserControlConfig).IsValid);
    }

    [Fact]
    public void A_file_without_parameters_gets_the_member()
    {
        var result = Apply("{\r\n  \"description\": \"x\"\r\n}", """[{"name":"Speed","type":"Number"}]""");
        using var document = JsonDocument.Parse(result.Text);
        Assert.Equal("data-tchmi-speed", Assert.Single(HmiUserControlConfigEditor.ReadParameters(result.Text)).AttributeName);
        Assert.StartsWith("{\r\n  \"description\": \"x\",\r\n  \"parameters\": [\r\n    {\r\n      \"name\"", result.Text, StringComparison.Ordinal);
    }
}
