using System.Text.Json;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.Tests.Catalog;

namespace TwinCatMcp.Hmi.Tests.Scripts;

public sealed class HmiTscRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "Tsc", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Output_is_parsed_into_diagnostics_and_emitted_files()
    {
        var project = Path.Combine(_root, "HMI");
        var output = string.Join("\r\n",
            "Functions/FormatSpeed.ts(4,17): error TS2304: Cannot find name 'x'.",
            "  The name was declared elsewhere.",
            "error TS5083: Cannot read file 'C:/x/tsconfig.base.json'.",
            "Functions/Other.ts(1,1): warning TS6133: 'y' is declared but its value is never read.",
            $"TSFILE: {project.Replace('\\', '/')}/Functions/FormatSpeed.js",
            $"TSFILE: {project.Replace('\\', '/')}/Functions/FormatSpeed.d.ts",
            "");
        var (diagnostics, emitted) = HmiTscRunner.Parse(output, project);
        Assert.Equal(3, diagnostics.Count);
        Assert.Equal(new HmiTscDiagnostic("Functions/FormatSpeed.ts", 4, 17, "error", "TS2304", "Cannot find name 'x'. The name was declared elsewhere."), diagnostics[0]);
        Assert.Equal(new HmiTscDiagnostic(null, null, null, "error", "TS5083", "Cannot read file 'C:/x/tsconfig.base.json'."), diagnostics[1]);
        Assert.Equal("warning", diagnostics[2].Severity);
        Assert.Equal(["Functions/FormatSpeed.js", "Functions/FormatSpeed.d.ts"], emitted);
    }

    [Fact]
    public void A_subset_config_extends_the_project_and_keeps_its_typings()
    {
        var project = Path.Combine(_root, "HMI");
        Directory.CreateDirectory(project);
        var tsconfig = Path.Combine(project, "tsconfig.json");
        File.WriteAllText(tsconfig, """
            {
              // comments are allowed
              "compilerOptions": { "module": "none" },
              "include": [ "../Packages/Framework/TcHmi.d.ts" ],
              "files": [ "A.ts", "B.ts" ],
            }
            """);
        var config = JsonDocument.Parse(HmiTscRunner.SubsetConfig(tsconfig, [Path.Combine(project, "B.ts")])).RootElement;
        Assert.Equal(tsconfig.Replace('\\', '/'), config.GetProperty("extends").GetString());
        Assert.Equal([Path.Combine(project, "B.ts").Replace('\\', '/')], config.GetProperty("files").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([Path.GetFullPath(Path.Combine(_root, "Packages", "Framework", "TcHmi.d.ts")).Replace('\\', '/')],
            config.GetProperty("include").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void The_pinned_compiler_is_preferred_and_a_missing_one_is_explained()
    {
        using var fixture = new CatalogFixture();
        var packages = Path.Combine(fixture.Root, "Packages");
        Assert.Null(HmiTscRunner.FindTsc(HmiPackages.Read(fixture.ProjectDirectory)));
        Assert.Contains("restore", HmiTscRunner.Locate(HmiPackages.Read(fixture.ProjectDirectory)).Problem, StringComparison.OrdinalIgnoreCase);

        foreach (var version in new[] { "4.9.5", "5.0.0" })
        {
            var tsc = Path.Combine(packages, $"Microsoft.TypeScript.MSBuild.{version}", "tools", "tsc", "tsc.js");
            Directory.CreateDirectory(Path.GetDirectoryName(tsc)!);
            File.WriteAllText(tsc, "// tsc");
        }
        Assert.EndsWith(Path.Combine("Microsoft.TypeScript.MSBuild.5.0.0", "tools", "tsc", "tsc.js"), HmiTscRunner.FindTsc(HmiPackages.Read(fixture.ProjectDirectory)));
    }

    [Fact]
    public void Paths_inside_the_project_become_urls()
    {
        var project = Path.Combine(_root, "HMI");
        Assert.Equal("Functions/A.js", HmiTscRunner.ToProjectPath(Path.Combine(project, "Functions", "A.js").Replace('\\', '/'), project));
        Assert.Equal("Functions/A.ts", HmiTscRunner.ToProjectPath("Functions/A.ts", project));
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "x.d.ts")), HmiTscRunner.ToProjectPath(Path.Combine(_root, "x.d.ts"), project));
    }

    /// <summary>
    /// The generated scripts compile with zero diagnostics in both styles with a real compiler: a module none project
    /// (namespace script) and an ES2022 project (ES module importing the framework through tsconfig paths). Runs when
    /// this machine has node and a restored TypeScript and Framework package in a TwinCatMcp scratch copy.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("ES2022")]
    public async Task Generated_functions_compile_cleanly_with_the_real_compiler(string module)
    {
        var scratch = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-scratch");
        var packagesFolder = Directory.Exists(scratch)
            ? Directory.EnumerateDirectories(scratch).Select(d => Path.Combine(d, "Packages")).FirstOrDefault(Directory.Exists)
            : null;
        var tsc = packagesFolder is null ? null : Directory.EnumerateDirectories(packagesFolder, "Microsoft.TypeScript.MSBuild.*")
            .Select(d => Path.Combine(d, "tools", "tsc", "tsc.js")).FirstOrDefault(File.Exists);
        var framework = packagesFolder is null ? null : Directory.EnumerateDirectories(packagesFolder, HmiPackages.FrameworkId + ".*")
            .Select(d => Path.Combine(d, "runtimes", HmiPackages.RuntimeFolder)).FirstOrDefault(d => File.Exists(Path.Combine(d, "index.esm.d.ts")));
        var node = HmiTscRunner.FindNode();
        if (tsc is null || framework is null || node is null)
            return;

        var project = Path.Combine(_root, "HMI-" + module);
        Directory.CreateDirectory(Path.Combine(project, "Functions"));
        var fw = framework.Replace('\\', '/');
        var paths = module == "none" ? "" : $$"""
            "paths": {
              "Beckhoff.TwinCAT.HMI.Framework/*": [ "{{fw}}/*" ],
              "Beckhoff.TwinCAT.HMI.Framework": [ "{{fw}}/index.esm.d.ts" ]
            },
            """;
        File.WriteAllText(Path.Combine(project, "tsconfig.json"), $$"""
            {
              "compilerOptions": {
                "module": "{{module}}",
                "target": "ES2022",
                "skipLibCheck": true,
                "lib": [ "DOM", "DOM.Iterable", "ES2023" ],
                {{paths}}
                "types": [],
                "declaration": true,
                "sourceMap": true,
                "noEmitOnError": true,
                "noImplicitAny": false,
                "noImplicitThis": true,
                "noImplicitReturns": true,
                "strictFunctionTypes": false,
                "alwaysStrict": {{(module == "none" ? "false" : "true")}}
              },
              "include": [ "{{fw}}/TcHmi.d.ts" ],
              "files": [ "Functions/FormatSpeed.ts", "Functions/Startup.ts" ]
            }
            """);
        var style = HmiScriptTemplates.StyleOf(module);
        File.WriteAllText(Path.Combine(project, "Functions", "FormatSpeed.ts"), HmiScriptTemplates.Generate(new HmiScriptSpec(HmiScriptKind.Function, "FormatSpeed", "ts", style, "HMI",
            [new HmiFunctionArgumentSpec("value", "Number")], "String", "return value.toFixed(1) + ' m/min';")).Script);
        File.WriteAllText(Path.Combine(project, "Functions", "Startup.ts"), HmiScriptTemplates.Generate(new HmiScriptSpec(HmiScriptKind.CodeBehind, "Startup", "ts", style, "HMI",
            [], null, "console.log('started', data);")).Script);

        var result = await HmiTscRunner.RunAsync(node, tsc, project, project, noEmit: false, TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.True(result.Diagnostics.Count == 0, string.Join("\n", result.Diagnostics.Select(d => $"{d.File}({d.Line}): {d.Code} {d.Message}")) + result.OutputTail);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Functions/FormatSpeed.js", result.Emitted);
        var js = File.ReadAllText(Path.Combine(project, "Functions", "FormatSpeed.js"));
        Assert.Contains("registerFunctionEx", js, StringComparison.Ordinal);
        Assert.Equal(module != "none", HmiScriptLint.ModuleSyntax(js) is not null);
    }
}
