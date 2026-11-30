using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.Tests.Catalog;

namespace TwinCatMcp.Hmi.Tests.Scripts;

/// <summary>Golden tests of the generated scripts and function descriptions, in both script styles.</summary>
public sealed class HmiScriptTemplatesTests
{
    private const string Runtime = "../Packages/Beckhoff.TwinCAT.HMI.Framework.1.0.0/runtimes/native1.12-tchmi";

    private static HmiScriptSpec FormatSpeed(HmiScriptStyle style, string language = "ts") => new(
        HmiScriptKind.Function, "FormatSpeed", language, style, "HMI",
        [new HmiFunctionArgumentSpec("value", "Number")], "String", "return value.toFixed(1) + ' m/min';", null, Runtime);

    [Fact]
    public void Module_none_function_is_a_namespace_script_registered_by_its_full_name()
    {
        var generated = HmiScriptTemplates.Generate(FormatSpeed(HmiScriptStyle.Namespace));
        Assert.Equal(
            "module TcHmi {\r\n" +
            "\texport module Functions {\r\n" +
            "\t\texport module HMI {\r\n" +
            "\t\t\texport function FormatSpeed(value: number): string {\r\n" +
            "\t\t\t\treturn value.toFixed(1) + ' m/min';\r\n" +
            "\t\t\t}\r\n" +
            "\t\t}\r\n" +
            "\t}\r\n" +
            "}\r\n" +
            "TcHmi.Functions.registerFunctionEx('FormatSpeed', 'TcHmi.Functions.HMI', TcHmi.Functions.HMI.FormatSpeed);\r\n",
            generated.Script);
        Assert.Equal("JavaScript", generated.DependencyType);
        Assert.Equal("TcHmi.Functions.HMI", generated.FullNamespace);
        Assert.Null(HmiScriptLint.ModuleSyntax(generated.Script));
    }

    [Fact]
    public void Es_module_function_follows_the_TE2000_item_template()
    {
        var generated = HmiScriptTemplates.Generate(FormatSpeed(HmiScriptStyle.EsModule));
        Assert.Equal(
            "// \"Beckhoff.TwinCAT.HMI.Framework/*\" is mapped to the correct folder in runtime and in tsconfig.json\r\n" +
            "import {\r\n" +
            "  // Full es module version of TcHmi.Functions\r\n" +
            "  Functions,\r\n" +
            "} from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js';\r\n" +
            "\r\n" +
            "function FormatSpeed(value: number): string {\r\n" +
            "  return value.toFixed(1) + ' m/min';\r\n" +
            "}\r\n" +
            "Functions.registerFunctionEx(\r\n" +
            "  'FormatSpeed',\r\n" +
            "  'TcHmi.Functions.HMI',\r\n" +
            "  FormatSpeed,\r\n" +
            ");\r\n",
            generated.Script);
        Assert.Equal("EsModule", generated.DependencyType);
        Assert.NotNull(HmiScriptLint.ModuleSyntax(generated.Script));
    }

    [Fact]
    public void JavaScript_function_is_a_plain_script_with_the_typings_reference()
    {
        var generated = HmiScriptTemplates.Generate(FormatSpeed(HmiScriptStyle.Namespace, "js"));
        Assert.Equal(
            "// Keep these lines for a best effort IntelliSense in the editor.\r\n" +
            "// When this file is migrated to TypeScript in the future this line must be removed.\r\n" +
            "/// <reference path=\"" + Runtime + "/TcHmi.d.ts\" />\r\n" +
            "\r\n" +
            "function FormatSpeed(value) {\r\n" +
            "  return value.toFixed(1) + ' m/min';\r\n" +
            "}\r\n" +
            "TcHmi.Functions.registerFunctionEx(\r\n" +
            "  'FormatSpeed',\r\n" +
            "  'TcHmi.Functions.HMI',\r\n" +
            "  FormatSpeed,\r\n" +
            ");\r\n",
            generated.Script);
        Assert.Null(HmiScriptLint.ModuleSyntax(generated.Script));
    }

    [Fact]
    public void Function_description_has_the_template_layout()
    {
        var generated = HmiScriptTemplates.Generate(FormatSpeed(HmiScriptStyle.Namespace) with { Description = "Speed with unit." });
        Assert.Equal(
            "{\r\n" +
            "  \"$schema\": \"" + Runtime + "/Schema/FunctionDescription.Schema.json\",\r\n" +
            "  \"apiVersion\": 1,\r\n" +
            "  \"version\": {\r\n" +
            "    \"full\": \"0.0.0.0\",\r\n" +
            "    \"major\": 0,\r\n" +
            "    \"minor\": 0,\r\n" +
            "    \"revision\": 0,\r\n" +
            "    \"build\": 0\r\n" +
            "  },\r\n" +
            "  \"dependencyFiles\": [\r\n" +
            "    {\r\n" +
            "      \"name\": \"FormatSpeed.js\",\r\n" +
            "      \"type\": \"JavaScript\",\r\n" +
            "      \"description\": \"\"\r\n" +
            "    }\r\n" +
            "  ],\r\n" +
            "  \"function\": {\r\n" +
            "    \"name\": \"FormatSpeed\",\r\n" +
            "    \"namespace\": \"TcHmi.Functions.HMI\",\r\n" +
            "    \"displayName\": \"FormatSpeed\",\r\n" +
            "    \"description\": \"Speed with unit.\",\r\n" +
            "    \"waitMode\": \"Synchronous\",\r\n" +
            "    \"category\": \"\",\r\n" +
            "    \"returnValue\": {\r\n" +
            "      \"type\": \"tchmi:general#/definitions/String\"\r\n" +
            "    },\r\n" +
            "    \"arguments\": [\r\n" +
            "      {\r\n" +
            "        \"name\": \"value\",\r\n" +
            "        \"displayName\": \"value\",\r\n" +
            "        \"type\": \"tchmi:general#/definitions/Number\",\r\n" +
            "        \"description\": \"\",\r\n" +
            "        \"defaultValue\": null,\r\n" +
            "        \"required\": true,\r\n" +
            "        \"bindable\": true\r\n" +
            "      }\r\n" +
            "    ]\r\n" +
            "  }\r\n" +
            "}",
            generated.FunctionJson);
    }

    [Theory]
    [InlineData(HmiScriptStyle.Namespace, "String")]
    [InlineData(HmiScriptStyle.EsModule, null)]
    public void Generated_function_description_passes_the_schema(HmiScriptStyle style, string? returnType)
    {
        using var fixture = new CatalogFixture();
        var generated = HmiScriptTemplates.Generate(FormatSpeed(style) with { ReturnType = returnType });
        var check = HmiFrameworkSchemas.Check(generated.FunctionJson!, HmiPackages.Read(fixture.ProjectDirectory), HmiFrameworkSchemas.FunctionDescription);
        Assert.NotNull(check.SchemaPath);
        Assert.True(check.IsValid, string.Join("; ", check.Errors));
    }

    [Fact]
    public void Generated_function_description_passes_the_installed_framework_schema()
    {
        // The real schema of an installed Framework package, when this machine has one restored (read-only).
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-scratch");
        var schema = Directory.Exists(packages)
            ? Directory.EnumerateFiles(packages, HmiFrameworkSchemas.FunctionDescription, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6 }).FirstOrDefault()
            : null;
        if (schema is null)
            return;
        foreach (var style in new[] { HmiScriptStyle.Namespace, HmiScriptStyle.EsModule })
        {
            var generated = HmiScriptTemplates.Generate(FormatSpeed(style));
            var errors = HmiJsonSchema.Validate(generated.FunctionJson!, File.ReadAllText(schema));
            Assert.True(errors.Count == 0, string.Join("; ", errors));
        }
    }

    [Fact]
    public void A_flat_hand_written_description_fails_the_schema()
    {
        using var fixture = new CatalogFixture();
        const string flat = """{ "apiVersion": 1, "name": "X", "namespace": "TcHmi.Functions.HMI", "arguments": [ { "name": "v", "type": "tchmi:general#/definitions/Number", "required": "Yes" } ] }""";
        var check = HmiFrameworkSchemas.Check(flat, HmiPackages.Read(fixture.ProjectDirectory), HmiFrameworkSchemas.FunctionDescription);
        Assert.False(check.IsValid);
        Assert.Contains(check.Errors, e => e.Contains("\"function\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Code_behind_in_a_module_none_project_keeps_its_names_local()
    {
        var generated = HmiScriptTemplates.Generate(new HmiScriptSpec(HmiScriptKind.CodeBehind, "Startup", "ts", HmiScriptStyle.Namespace, "HMI", [], null, "console.log('started');"));
        Assert.Null(generated.FunctionJson);
        Assert.StartsWith("module TcHmi {\r\n\t// If you want to unregister", generated.Script, StringComparison.Ordinal);
        Assert.Contains("\tlet destroyOnInitialized = TcHmi.EventProvider.register(\r\n", generated.Script, StringComparison.Ordinal);
        Assert.Contains("\t    console.log('started');\r\n", generated.Script, StringComparison.Ordinal);
        Assert.EndsWith("\t);\r\n}\r\n", generated.Script, StringComparison.Ordinal);
        Assert.Null(HmiScriptLint.ModuleSyntax(generated.Script));
    }

    [Fact]
    public void Code_behind_in_an_es_module_project_follows_the_TE2000_template()
    {
        var generated = HmiScriptTemplates.Generate(new HmiScriptSpec(HmiScriptKind.CodeBehind, "Startup", "ts", HmiScriptStyle.EsModule, "HMI", [], null, null));
        Assert.Equal(
            "// \"Beckhoff.TwinCAT.HMI.Framework/*\" is mapped to the correct folder in runtime and in tsconfig.json\r\n" +
            "import {\r\n" +
            "  // Full es module version of TcHmi.EventProvider\r\n" +
            "  EventProvider,\r\n" +
            "} from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js';\r\n" +
            "\r\n" +
            "// If you want to unregister an event outside the event code you need to use the return value of the method register()\r\n" +
            "let destroyOnInitialized = EventProvider.register(\r\n" +
            "  'onInitialized',\r\n" +
            "  (e, data) => {\r\n" +
            "    // This event will be raised only once, so we can free resources.\r\n" +
            "    // It's best practice to use destroy function of the event object within the callback function to avoid conflicts.\r\n" +
            "    e.destroy();\r\n" +
            "    // ----------------------\r\n" +
            "    // Place your code here!\r\n" +
            "    // ----------------------\r\n" +
            "  },\r\n" +
            ");\r\n",
            generated.Script);
    }

    [Theory]
    [InlineData(null, "HMI", "HMI")]
    [InlineData(null, "My-Hmi 2", "MyHmi2")]
    [InlineData("TcHmi.Functions.Tools", "HMI", "Tools")]
    [InlineData("Tools.Text", "HMI", "Tools.Text")]
    public void Namespace_defaults_to_the_project_name(string? requested, string project, string expected)
        => Assert.Equal(expected, HmiScriptTemplates.NormalizeNamespace(requested, project));

    [Theory]
    [InlineData("2Fast")]
    [InlineData("return")]
    [InlineData("Format-Speed")]
    public void A_name_that_is_not_an_identifier_is_refused(string name)
        => Assert.Throws<ArgumentException>(() => HmiScriptTemplates.Generate(FormatSpeed(HmiScriptStyle.Namespace) with { Name = name }));

    [Theory]
    [InlineData("Number", "tchmi:general#/definitions/Number", "number")]
    [InlineData("int", "tchmi:general#/definitions/INT", "number")]
    [InlineData("bool", "tchmi:general#/definitions/Boolean", "boolean")]
    [InlineData("tchmi:framework#/definitions/Color", "tchmi:framework#/definitions/Color", "any")]
    public void Types_map_to_tchmi_refs_and_TypeScript(string type, string reference, string ts)
    {
        Assert.Equal(reference, HmiScriptTemplates.NormalizeType(type));
        Assert.Equal(ts, HmiScriptTemplates.TsType(reference));
    }

    [Fact]
    public void An_unknown_type_name_is_refused()
        => Assert.Throws<ArgumentException>(() => HmiScriptTemplates.NormalizeType("Speed"));

    [Theory]
    [InlineData(HmiScriptStyle.EsModule, HmiScriptKind.Function)]
    [InlineData(HmiScriptStyle.Namespace, HmiScriptKind.Function)]
    [InlineData(HmiScriptStyle.Namespace, HmiScriptKind.CodeBehind)]
    public void The_body_is_not_changed_inside_template_literals(HmiScriptStyle style, HmiScriptKind kind)
    {
        // The second line of the template literal is string content: its two leading blanks and trailing blank stay.
        const string body = "const text = `Speed:\n  ${value} m/min \n`;\nreturn text;";
        var arguments = kind == HmiScriptKind.Function ? new List<HmiFunctionArgumentSpec> { new("value", "Number") } : [];
        var script = HmiScriptTemplates.Generate(new HmiScriptSpec(kind, "FormatSpeed", "ts", style, "HMI", arguments,
            kind == HmiScriptKind.Function ? "String" : null, body), "\n").Script;
        Assert.Contains("`Speed:\n  ${value} m/min \n`;\n", script, StringComparison.Ordinal);
        // The code around it is still indented.
        Assert.Matches(@"\n[ \t]+return text;\n", script);
    }

    [Fact]
    public void Template_literal_lines_follow_nesting_strings_and_comments()
    {
        string[] lines =
        [
            "const a = `x ${f({ b: `in",   // ends inside the nested literal
            "ner`})} y",                    // back in the outer literal
            "end`; // a ` in a comment",    // outside
            "const s = '`';",               // a backtick in a string
            "/* ` */ const t = 1;",         // a backtick in a block comment
        ];
        Assert.Equal([(false, true), (true, true), (true, false), (false, false), (false, false)],
            HmiScriptTemplates.TemplateLiteralLines(lines));
    }
}
