using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// compile_hmi_scripts never lets tsc write into never-written folders, refuses redirected outputs and reports the
/// outputs of imported modules truthfully. tsc is replaced by a stand-in that does what tsc does for the flags the
/// tool uses (--showConfig, --listFilesOnly, --listEmittedFiles; outputs next to each source, imports followed).
/// </summary>
public sealed class HmiCompileSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiCompile", Guid.NewGuid().ToString("N"));
    private string Hmi => Path.Combine(_root, "HMI");

    private const string StandInTsc = """
        const fs = require('fs'), path = require('path');
        const args = process.argv.slice(2);
        let p = args[args.indexOf('-p') + 1];
        if (fs.statSync(p).isDirectory()) p = path.join(p, 'tsconfig.json');
        const load = f => JSON.parse(fs.readFileSync(f, 'utf8'));
        const cfg = load(p);
        let options = {};
        if (cfg.extends) options = Object.assign(options, load(path.resolve(path.dirname(p), cfg.extends)).compilerOptions || {});
        options = Object.assign(options, cfg.compilerOptions || {});
        if (args.includes('--showConfig')) { console.log(JSON.stringify({ compilerOptions: options }, null, 2)); process.exit(0); }
        const program = [];
        const visit = f => {
          if (program.includes(f) || !fs.existsSync(f)) return;
          program.push(f);
          for (const m of fs.readFileSync(f, 'utf8').matchAll(/from '\.\/(\w+)'/g)) visit(path.join(path.dirname(f), m[1] + '.ts'));
        };
        for (const f of cfg.files || []) visit(path.isAbsolute(f) ? path.normalize(f) : path.join(path.dirname(p), f));
        if (args.includes('--listFilesOnly')) { for (const f of program) console.log(f.replace(/\\/g, '/')); process.exit(0); }
        if (args.includes('--noEmit')) process.exit(0);
        for (const f of program) {
          const js = f.replace(/\.ts$/, '.js');
          fs.writeFileSync(js, '// emitted from ' + path.basename(f));
          console.log('TSFILE: ' + js.replace(/\\/g, '/'));
        }
        """;

    public HmiCompileSafetyTests()
    {
        Directory.CreateDirectory(Path.Combine(Hmi, "Properties"));
        File.WriteAllText(Path.Combine(Hmi, "HMI.hmiproj"), "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup /></Project>");
        File.WriteAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json"), "{ }");
        var tsc = Path.Combine(_root, "Packages", "Microsoft.TypeScript.MSBuild.5.0.0", "tools", "tsc", "tsc.js");
        Directory.CreateDirectory(Path.GetDirectoryName(tsc)!);
        File.WriteAllText(tsc, StandInTsc);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void Write(string url, string text)
    {
        var full = Path.Combine(Hmi, url.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void Tsconfig(string files, string options = "\"module\": \"none\"")
        => File.WriteAllText(Path.Combine(Hmi, "tsconfig.json"), $"{{ \"compilerOptions\": {{ {options} }}, \"files\": [{files}] }}");

    private async Task<JsonElement> CompileAsync(params string[] files)
    {
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = new SafetyGate(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_root, "audit.log"), NullLogger<OperationAuditLog>.Instance));
        return JsonDocument.Parse(await HmiScriptTools.CompileHmiScripts(index, session, safety, files.Length > 0 ? files : null)).RootElement.Clone();
    }

    private static bool Ready => OperatingSystem.IsWindows() && HmiTscRunner.FindNode() is not null;

    [Theory]
    [InlineData("Server/Leak.ts", "Server/Leak.js")]
    [InlineData("bin/Leak.ts", "bin/Leak.js")]
    public async Task Compile_of_a_ts_in_a_never_written_folder_is_refused(string source, string output)
    {
        if (!Ready)
            return;
        Tsconfig("");
        Write(source, "var x = 1;");
        var result = await CompileAsync(source);
        Assert.False(File.Exists(Path.Combine(Hmi, output.Replace('/', '\\'))), $"compile_hmi_scripts wrote {output}. Result: {result}");
        Assert.False(result.GetProperty("Applied").GetBoolean());
    }

    [Fact]
    public async Task A_whole_project_compile_that_reaches_a_never_written_folder_is_refused()
    {
        if (!Ready)
            return;
        Tsconfig("\"Functions/A.ts\", \"Server/Leak.ts\"");
        Write("Functions/A.ts", "var a = 1;");
        Write("Server/Leak.ts", "var x = 1;");
        var result = await CompileAsync();
        Assert.False(File.Exists(Path.Combine(Hmi, "Server", "Leak.js")));
        Assert.False(File.Exists(Path.Combine(Hmi, "Functions", "A.js")));
        Assert.Contains("Server/Leak.js", result.GetProperty("Reason").GetString());
    }

    [Fact]
    public async Task Redirected_outputs_are_refused()
    {
        if (!Ready)
            return;
        Tsconfig("\"Functions/A.ts\"", "\"module\": \"es2020\", \"outDir\": \"../Elsewhere\"");
        Write("Functions/A.ts", "export const a = 1;");
        var result = await CompileAsync("Functions/A.ts");
        Assert.False(result.GetProperty("Applied").GetBoolean());
        Assert.Contains("outDir", result.GetProperty("Reason").GetString());
        Assert.False(File.Exists(Path.Combine(Hmi, "Functions", "A.js")));
    }

    [Fact]
    public async Task Outputs_of_imported_modules_are_reported_with_their_previous_hash()
    {
        if (!Ready)
            return;
        Tsconfig("\"Functions/A.ts\", \"Functions/B.ts\"", "\"module\": \"es2020\"");
        Write("Functions/A.ts", "import { b } from './B';\nexport const a = b;");
        Write("Functions/B.ts", "export const b = 1;");
        Write("Functions/B.js", "// old output");
        var result = await CompileAsync("Functions/A.ts");
        Assert.True(result.GetProperty("Applied").GetBoolean(), result.ToString());
        var files = result.GetProperty("Files").EnumerateArray().ToDictionary(f => f.GetProperty("Path").GetString()!, f => f);
        Assert.Equal("compiled (new)", files["Functions/A.js"].GetProperty("Action").GetString());
        Assert.Equal("compiled", files["Functions/B.js"].GetProperty("Action").GetString());
        Assert.True(files["Functions/B.js"].TryGetProperty("Sha256Before", out var old) && old.GetString() is { Length: > 0 });
        Assert.Contains("HmiCompile", File.ReadAllText(Path.Combine(_root, "audit.log")));
    }
}
