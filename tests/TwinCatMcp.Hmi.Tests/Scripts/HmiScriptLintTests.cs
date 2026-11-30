using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.Tests.Catalog;

namespace TwinCatMcp.Hmi.Tests.Scripts;

/// <summary>Function descriptions and scripts that the framework would drop or fail at load.</summary>
public sealed class HmiScriptLintTests : IDisposable
{
    private readonly CatalogFixture _fixture = new();

    public HmiScriptLintTests()
    {
        _fixture.Write("tsconfig.json", """{ "compilerOptions": { "module": "none" }, "files": [] }""");
        // The catalog fixture's own short description (no script) is not what these tests look at.
        File.Delete(Path.Combine(_fixture.ProjectDirectory, "Functions", "ProjectFunc.function.json"));
        Function("Good", "HMI", HmiScriptStyle.Namespace);
    }

    public void Dispose() => _fixture.Dispose();

    private void Function(string name, string ns, HmiScriptStyle style, string? registeredNamespace = null)
    {
        var generated = HmiScriptTemplates.Generate(new HmiScriptSpec(HmiScriptKind.Function, name, "ts", style, ns,
            [new HmiFunctionArgumentSpec("value", "Number")], "String", "return String(value);"));
        var script = generated.Script;
        if (registeredNamespace is not null)
            script = script.Replace($"'TcHmi.Functions.{ns}'", $"'TcHmi.Functions.{registeredNamespace}'", StringComparison.Ordinal);
        _fixture.Write($"Functions/{name}.ts", script);
        _fixture.Write($"Functions/{name}.function.json", generated.FunctionJson!);
    }

    private IReadOnlyList<HmiProjectIssue> Lint(IReadOnlyCollection<string>? scripts = null)
        => HmiScriptLint.Check(HmiProject.Load(Path.Combine(_fixture.ProjectDirectory, "HMI.hmiproj")), HmiPackages.Read(_fixture.ProjectDirectory), scripts);

    [Fact]
    public void A_generated_function_has_no_findings()
        => Assert.Empty(Lint());

    [Fact]
    public void A_flat_function_description_is_invalid()
    {
        _fixture.Write("Functions/Flat.js", "TcHmi.Functions.registerFunctionEx('Flat', 'TcHmi.Functions.HMI', Flat);");
        _fixture.Write("Functions/Flat.function.json", """{ "name": "Flat", "namespace": "TcHmi.Functions.HMI", "arguments": [] }""");
        var issue = Assert.Single(Lint());
        Assert.Equal("INVALID_FUNCTION_JSON", issue.Code);
        Assert.Equal(HmiIssueSeverity.Error, issue.Severity);
        Assert.Equal("Functions/Flat.function.json", issue.Path);
    }

    [Fact]
    public void Broken_json_is_invalid()
    {
        _fixture.Write("Functions/Broken.function.json", "{ \"function\": ");
        Assert.Equal("INVALID_FUNCTION_JSON", Assert.Single(Lint()).Code);
    }

    [Fact]
    public void A_script_that_registers_another_namespace_is_reported()
    {
        Function("Moved", "HMI", HmiScriptStyle.Namespace, registeredNamespace: "Other");
        var issue = Assert.Single(Lint());
        Assert.Equal("FUNCTION_NAMESPACE_MISMATCH", issue.Code);
        Assert.Contains("TcHmi.Functions.Other.Moved", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_namespace_script_loaded_as_es_module_is_an_error()
    {
        Function("Loaded", "HMI", HmiScriptStyle.Namespace);
        var path = Path.Combine(_fixture.ProjectDirectory, "Functions", "Loaded.function.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"JavaScript\"", "\"EsModule\"", StringComparison.Ordinal));
        var issue = Assert.Single(Lint());
        Assert.Equal("FUNCTION_DEPENDENCY_TYPE", issue.Code);
    }

    [Fact]
    public void An_es_module_loaded_as_javascript_is_an_error()
    {
        Function("Imported", "HMI", HmiScriptStyle.EsModule);
        var path = Path.Combine(_fixture.ProjectDirectory, "Functions", "Imported.function.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"EsModule\"", "\"JavaScript\"", StringComparison.Ordinal));
        Assert.Contains(Lint(), i => i.Code == "FUNCTION_DEPENDENCY_TYPE" && i.Path == "Functions/Imported.function.json");
    }

    [Fact]
    public void A_module_registered_as_a_classic_script_in_tchmiconfig_is_an_error()
    {
        // What AddExistingItem_2 does without IncludeAs=JavascriptModule (seen live on an ES2022 starter project).
        _fixture.Write("tsconfig.json", """{ "compilerOptions": { "module": "ES2022" }, "files": [] }""");
        File.Delete(Path.Combine(_fixture.ProjectDirectory, "Functions", "Good.function.json"));
        Function("Imported", "HMI", HmiScriptStyle.EsModule);
        _fixture.Write("Properties/tchmiconfig.json", """{ "dependencyFiles": [ { "name": "Functions/Imported.js", "description": "", "type": "JavaScript" } ], "userFunctions": [ { "url": "Functions/Imported.js" } ] }""");
        var issue = Assert.Single(Lint());
        Assert.Equal("FUNCTION_DEPENDENCY_TYPE", issue.Code);
        Assert.Contains("Include As", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Module_syntax_in_a_compiled_script_of_a_module_none_project_is_an_error()
    {
        _fixture.Write("Scripts/Esm.ts", "// a comment\nimport { Functions } from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js';\n");
        var issues = Lint(["Scripts/Esm.ts", "Functions/Good.ts"]);
        var issue = Assert.Single(issues);
        Assert.Equal("ESM_IN_MODULE_NONE", issue.Code);
        Assert.Equal("Scripts/Esm.ts", issue.Path);
    }

    [Fact]
    public void The_validator_reports_an_invalid_function_description()
    {
        _fixture.Write("Functions/Flat.function.json", """{ "name": "Flat" }""");
        var issues = HmiPageValidator.Validate(HmiWorkspace.Load(Path.Combine(_fixture.ProjectDirectory, "HMI.hmiproj")));
        Assert.Contains(issues, i => i.Code == "INVALID_FUNCTION_JSON" && i.Path == "Functions/Flat.function.json");
    }

    [Fact]
    public void The_validator_reports_each_finding_once()
    {
        // The project-level script checks (Phase 4) run beside the registry consistency checks: a finding both could
        // see must still be listed once.
        _fixture.Write("Functions/Flat.function.json", """{ "name": "Flat" }""");
        _fixture.Write("Scripts/Esm.ts", "import { Functions } from 'x';\nexport function Esm() {}\n");
        Function("Other", "Elsewhere", HmiScriptStyle.Namespace, registeredNamespace: "HMI");
        var issues = HmiPageValidator.Validate(HmiWorkspace.Load(Path.Combine(_fixture.ProjectDirectory, "HMI.hmiproj")));
        Assert.NotEmpty(issues);
        var duplicates = issues.GroupBy(i => (i.Code, i.Path, i.Line, i.ControlId, i.Message)).Where(g => g.Count() > 1).Select(g => g.Key.Code).ToList();
        Assert.Empty(duplicates);
    }

    [Theory]
    [InlineData("import { A } from './a';", true)]
    [InlineData("export default function x() {}", true)]
    [InlineData("// import { A } from './a';", false)]
    [InlineData("module TcHmi { export module Functions { export function x() {} } }", false)]
    public void Module_syntax_is_found_outside_comments(string script, bool expected)
        => Assert.Equal(expected, HmiScriptLint.ModuleSyntax(script) is not null);
}
