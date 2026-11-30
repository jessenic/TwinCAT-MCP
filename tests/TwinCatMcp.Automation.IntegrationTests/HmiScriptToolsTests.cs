using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.UserControls;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>The Phase 4 tools without an IDE: what they refuse and what they leave alone.</summary>
public sealed class HmiScriptToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiScripts", Guid.NewGuid().ToString("N"));
    private string Hmi => Path.Combine(_root, "HMI");

    public HmiScriptToolTests()
    {
        Directory.CreateDirectory(Path.Combine(Hmi, "Properties"));
        Directory.CreateDirectory(Path.Combine(Hmi, "Controls"));
        File.WriteAllText(Path.Combine(Hmi, "HMI.hmiproj"),
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup><Content Include=\"Controls\\Motor.usercontrol\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json"), "{ \"userControls\": [ { \"url\": \"Controls/Motor.usercontrol\" } ] }");
        File.WriteAllText(Path.Combine(Hmi, "tsconfig.json"), "{ \"compilerOptions\": { \"module\": \"none\" }, \"files\": [] }");
        File.WriteAllText(Path.Combine(Hmi, "Controls", "Motor.usercontrol"),
            "<div id=\"Motor\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\">\r\n\r\n</div>");
        File.WriteAllText(Path.Combine(Hmi, "Controls", "Motor.usercontrol.json"), "{\r\n  \"parameters\": []\r\n}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static SafetyGate Safety(string root)
        => new(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(root, "audit.log"), NullLogger<OperationAuditLog>.Instance));

    [Fact]
    public async Task Files_mode_writes_are_refused_and_nothing_changes()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety(_root);
        var json = Path.Combine(Hmi, "Controls", "Motor.usercontrol.json");
        var before = File.ReadAllText(json);

        using var upsert = JsonDocument.Parse("""[{"name":"Speed","type":"Number"}]""");
        var parameters = JsonDocument.Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, "Controls/Motor.usercontrol",
            [.. upsert.RootElement.EnumerateArray()])).RootElement;
        Assert.False(parameters.GetProperty("Applied").GetBoolean());
        Assert.Equal("Files", parameters.GetProperty("Mode").GetString());
        Assert.Contains("open_xae_project", parameters.GetProperty("Reason").GetString());
        Assert.Equal(before, File.ReadAllText(json));

        var function = JsonDocument.Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return '';")).RootElement;
        Assert.False(function.GetProperty("Applied").GetBoolean());
        Assert.False(Directory.Exists(Path.Combine(Hmi, "Functions")));
    }

    [Fact]
    public async Task Compile_without_a_restored_compiler_says_what_is_missing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var result = JsonDocument.Parse(await HmiScriptTools.CompileHmiScripts(index, session, Safety(_root), noEmit: true)).RootElement;
        Assert.False(result.GetProperty("Applied").GetBoolean());
        Assert.Contains("TypeScript", result.GetProperty("Reason").GetString());
    }
}

/// <summary>
/// create_hmi_function, set_hmi_usercontrol_parameters, add_usercontrol and compile_hmi_scripts against a real XAE
/// on a scratch copy (TWINCAT_E2E=1, TWINCAT_E2E_HMI=&lt;scratch .sln&gt;): the function is registered and compiles,
/// the user control gets its parameters, a host is placed with them, and everything is deleted again.
/// </summary>
public sealed class HmiScriptsE2eTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly StaThreadDispatcher _dispatcher = new();
    private XaeShellSession? _session;

    public Task InitializeAsync()
    {
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions { ShowIde = false }), NullLogger<XaeShellSession>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_session is not null)
            await _session.DisposeAsync();
        _dispatcher.Dispose();
    }

    [HmiE2eFact]
    public async Task FunctionUserControlAndHost()
    {
        var session = _session!;
        var solution = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")!;
        await session.OpenProjectAsync(solution, CancellationToken.None);
        var project = Assert.Single(await session.ListHmiProjectsAsync(CancellationToken.None));
        using var index = new PlcProjectIndex(Path.GetDirectoryName(solution)!);
        var safety = new SafetyGate(Options.Create(new SafetyOptions()),
            new OperationAuditLog(Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "hmi-e2e-audit.log"), NullLogger<OperationAuditLog>.Instance));
        await using var browser = new HmiPreviewBrowser();

        var tag = Guid.NewGuid().ToString("N")[..6];
        var function = $"McpE2eFormat{tag}";
        var userControl = $"McpE2eMotor{tag}";
        var content = $"McpE2ePage{tag}";
        var created = new List<string>();
        static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
        static JsonElement[] Items(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone())];

        try
        {
            using var args = JsonDocument.Parse("""[{"name":"value","type":"Number"}]""");
            var fn = Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, $"McpTest/{function}", "return value.toFixed(1) + ' m/min';",
                arguments: [.. args.RootElement.EnumerateArray()], returnType: "String", refreshDesigner: true));
            output.WriteLine(fn.ToString());
            created.Add($"McpTest\\{function}.ts");
            Assert.True(fn.GetProperty("Applied").GetBoolean(), fn.ToString());
            Assert.StartsWith("lists", fn.GetProperty("Registry").GetProperty("UserFunctions").GetString());
            Assert.Equal(0, fn.GetProperty("Compile").GetProperty("Errors").GetInt32());
            Assert.True(File.Exists(Path.Combine(project.ProjectDirectory, "McpTest", function + ".js")));

            var uc = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "usercontrol", $"McpTest/{userControl}", 240, 80));
            created.Add($"McpTest\\{userControl}.usercontrol");
            Assert.True(uc.GetProperty("Applied").GetBoolean(), uc.ToString());
            var parameters = Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, $"McpTest/{userControl}.usercontrol",
                Items("""[{"name":"Caption","type":"String","defaultValue":"MOTOR"},{"name":"Speed","type":"Number","required":true}]""")));
            output.WriteLine(parameters.ToString());
            Assert.True(parameters.GetProperty("Applied").GetBoolean(), parameters.ToString());
            Assert.Equal(["Caption", "Speed"], HmiUserControlConfigEditor.ReadParameters(
                File.ReadAllText(Path.Combine(project.ProjectDirectory, "McpTest", userControl + ".usercontrol.json"))).Select(p => p.Name));

            var page = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", $"McpTest/{content}", 600, 300));
            created.Add($"McpTest\\{content}.content");
            Assert.True(page.GetProperty("Applied").GetBoolean(), page.ToString());
            var add = Items($$$"""[{"op":"add_usercontrol","userControl":"McpTest/{{{userControl}}}.usercontrol","left":10,"top":10,"parameters":{"Speed":"%f%TcHmi.Functions.{{{project.Name}}}.{{{function}}}(1)%/f%"}}]""");
            var edited = Parse(((TextContentBlock)(await HmiAuthoringTools.EditHmiPage(index, session, safety, browser, $"McpTest/{content}.content", add,
                page.GetProperty("Sha256").GetString(), validate: "warn")).Content[0]).Text);
            output.WriteLine(edited.ToString());
            Assert.True(edited.GetProperty("Applied").GetBoolean(), edited.ToString());
            var host = HmiMarkupDocument.Load(Path.Combine(project.ProjectDirectory, "McpTest", content + ".content")).Root.Children.Single();
            Assert.Equal($"McpTest/{userControl}.usercontrol", host.GetValue("target-user-control"));
            Assert.Equal("MOTOR", host.GetValue("caption"));

            // Removing a parameter with updateHosts takes it off the host too.
            var removed = Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, $"McpTest/{userControl}.usercontrol", remove: ["Caption"], updateHosts: true));
            output.WriteLine(removed.ToString());
            Assert.True(removed.GetProperty("Applied").GetBoolean(), removed.ToString());
            Assert.Null(HmiMarkupDocument.Load(Path.Combine(project.ProjectDirectory, "McpTest", content + ".content")).Root.Children.Single().GetAttribute("data-tchmi-caption"));

            var compile = Parse(await HmiScriptTools.CompileHmiScripts(index, session, safety, [$"McpTest/{function}.ts"]));
            Assert.Equal(0, compile.GetProperty("Compile").GetProperty("Errors").GetInt32());
        }
        finally
        {
            foreach (var item in created.AsEnumerable().Reverse())
            {
                await session.WithHmiAsync(automation =>
                {
                    var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
                    try { ((ITcHmiItem)hmi).DeleteChild(item); } catch (System.Runtime.InteropServices.COMException) { }
                    return 0;
                }, CancellationToken.None);
            }
            await session.WithHmiAsync(automation =>
            {
                var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
                hmi.ChangeStartupView((string)hmi.GetConfigValue(ConfigFields.StartupView));
                return 0;
            }, CancellationToken.None);
            foreach (var leftover in new[] { ".js", ".d.ts", ".js.map" }.Select(e => Path.Combine(project.ProjectDirectory, "McpTest", function + e)))
                if (File.Exists(leftover))
                    File.Delete(leftover);
            await session.SaveAllAsync("e2e", CancellationToken.None);
            await session.CloseProjectAsync(CancellationToken.None);
        }
    }
}
