using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>The lifecycle tools without an IDE: what they refuse, and their pure parts.</summary>
public sealed class HmiLifecycleToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiLifecycle", Guid.NewGuid().ToString("N"));

    public HmiLifecycleToolTests()
    {
        var hmi = Path.Combine(_root, "HMI");
        Directory.CreateDirectory(Path.Combine(hmi, "Properties"));
        Directory.CreateDirectory(Path.Combine(hmi, "Pages"));
        File.WriteAllText(Path.Combine(hmi, "HMI.hmiproj"),
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup><Content Include=\"Pages\\Motors.content\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(hmi, "Properties", "tchmiconfig.json"), "{ \"content\": [ \"Pages/Motors.content\" ] }");
        File.WriteAllText(Path.Combine(hmi, "packages.config"),
            "<packages><package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" targetFramework=\"native1.12-tchmi\" /></packages>");
        File.WriteAllText(Path.Combine(hmi, "Pages", "Motors.content"),
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n</div>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private SafetyGate Safety()
        => new(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_root, "audit.log"), NullLogger<OperationAuditLog>.Instance));

    [Fact]
    public async Task Files_mode_changes_are_refused_and_nothing_changes()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety();
        var page = Path.Combine(_root, "HMI", "Pages", "Motors.content");

        // Delete and rename work in Files mode only when asked for (ideMode:'files'); without it they point there.
        foreach (var json in new[]
                 {
                     await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Pages/Motors.content", confirm: true, dryRun: false),
                     await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Pages/Motors.content", "Pages/Drives.content"),
                 })
        {
            var root = JsonDocument.Parse(json).RootElement;
            Assert.False(root.GetProperty("Applied").GetBoolean(), json);
            Assert.Equal("Files", root.GetProperty("Mode").GetString());
            Assert.Contains("ideMode:'files'", root.GetProperty("Reason").GetString());
        }
        // Build, package changes and symbol mapping need TE2000 itself.
        foreach (var json in new[]
                 {
                     await HmiLifecycleTools.BuildHmiProject(index, session, safety),
                     await HmiLifecycleTools.ManageHmiPackages(index, session, safety, "remove", "Beckhoff.TwinCAT.HMI.Framework", dryRun: false),
                     await HmiLifecycleTools.MapHmiSymbol(index, session, safety, "PLC1.MAIN.bStart", dryRun: false),
                 })
        {
            var root = JsonDocument.Parse(json).RootElement;
            Assert.False(root.GetProperty("Applied").GetBoolean(), json);
            Assert.Equal("Files", root.GetProperty("Mode").GetString());
            Assert.Contains("needs TE2000", root.GetProperty("Reason").GetString());
        }
        Assert.True(File.Exists(page));
        Assert.False(File.Exists(Path.Combine(_root, "HMI", "Pages", "Drives.content")));

        var restore = JsonDocument.Parse(await HmiLifecycleTools.ManageHmiPackages(index, session, safety, "restore")).RootElement;
        Assert.Contains("restore_hmi_packages", restore.GetProperty("Reason").GetString());

        // list works without an IDE and never needs one.
        var list = JsonDocument.Parse(await HmiLifecycleTools.ManageHmiPackages(index, session, safety)).RootElement;
        Assert.Equal("Files", list.GetProperty("Mode").GetString());
        var package = Assert.Single(list.GetProperty("Packages").EnumerateArray());
        Assert.Equal("Beckhoff.TwinCAT.HMI.Framework", package.GetProperty("Id").GetString());
        Assert.False(package.GetProperty("Restored").GetBoolean());
        Assert.True(list.GetProperty("RestoreNeeded").GetBoolean());
    }

    [Theory]
    [InlineData("PLC1.MAIN.bStart", "PLC1::MAIN::bStart")]
    [InlineData("PLC1.MAIN.fbMotor.stStatus.bRun", "PLC1::MAIN::fbMotor::stStatus::bRun")]
    [InlineData("PLC1.GVL.aValues[1].rValue", "PLC1::GVL::aValues[1]::rValue")]
    [InlineData("PLC1::MAIN::bStart", "PLC1::MAIN::bStart")]
    public void Ads_addresses_are_derived_from_the_dotted_path(string name, string address)
        => Assert.Equal(address, HmiLifecycleTools.AdsAddress(name));

    [Fact]
    public void Build_report_lists_only_new_entries_as_new_and_every_project_entry_as_current()
    {
        var old = new BuildErrorInfo("Warning", "Old warning", "HMI", @"C:\x\Pages\A.content", 3);
        var other = new BuildErrorInfo("Error", "PLC error", "PLC1", @"C:\x\MAIN.TcPOU", 10);
        var before = new HmiIdeMessages([old, other], "Build started\r\n", []);
        var added = new BuildErrorInfo("Error", "TS2304: Cannot find name 'x'.", "HMI", @"C:\x\Functions\FormatSpeed.ts", 7);
        var after = new HmiIdeMessages([old, other, added], "Build started\r\nCompiling TypeScript\r\nBuild failed\r\n", []);
        var report = HmiLifecycleTools.BuildReport(before, after, "HMI");
        var error = Assert.Single(report.NewErrors);
        Assert.Equal("TS2304: Cannot find name 'x'.", error.Description);
        Assert.Equal(7, error.Line);
        Assert.Empty(report.NewWarnings);
        Assert.Equal([added.Description], report.Errors.Select(e => e.Description));
        Assert.Equal([old.Description], report.Warnings.Select(e => e.Description));
        Assert.Equal(["Compiling TypeScript", "Build failed"], report.Output);
        Assert.Empty(HmiLifecycleTools.BuildReport(after, after, "HMI").NewErrors);
    }
}

/// <summary>
/// The lifecycle tools against a real XAE on a scratch copy (TWINCAT_E2E=1, TWINCAT_E2E_HMI=&lt;scratch .sln&gt;): two
/// contents, one shown by a region of the other; deleting the shown one is refused, the other is deleted with a backup
/// and no stale entry; the shown one is renamed and the region follows; a build adds no errors; packages are listed;
/// a PLC symbol mapping is planned (dry run).
/// </summary>
public sealed class HmiLifecycleE2eTests(ITestOutputHelper output) : IAsyncLifetime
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
    public async Task DeleteRenameBuildAndPackages()
    {
        var session = _session!;
        var solution = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")!;
        await session.OpenProjectAsync(solution, CancellationToken.None);
        var project = Assert.Single(await session.ListHmiProjectsAsync(CancellationToken.None));
        using var index = new PlcProjectIndex(Path.GetDirectoryName(solution)!);
        var trash = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "hmi-trash-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("TWINCAT_MCP_HMI_TRASH", trash);
        var safety = new SafetyGate(Options.Create(new SafetyOptions()),
            new OperationAuditLog(Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "hmi-e2e-audit.log"), NullLogger<OperationAuditLog>.Instance));

        var tag = Guid.NewGuid().ToString("N")[..6];
        var shown = $"McpLife/Shown{tag}";
        var host = $"McpLife/Host{tag}";
        var renamed = $"McpLife/Moved{tag}/Renamed{tag}.content";
        var created = new List<string>();
        try
        {
            Assert.True(Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", shown)).GetProperty("Applied").GetBoolean());
            created.Add(shown + ".content");
            using var ops = JsonDocument.Parse($$$"""[{"op":"add","type":"TcHmiRegion","id":"Region{{{tag}}}","left":0,"top":0,"width":400,"height":300,"attributes":{"TargetContent":"{{{shown}}}.content"}}]""");
            var hostResult = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", host, ops: [.. ops.RootElement.EnumerateArray()], validate: "warn"));
            output.WriteLine(hostResult.ToString());
            Assert.True(hostResult.GetProperty("Applied").GetBoolean());
            created.Add(host + ".content");

            // The shown content is referenced: refused.
            var refused = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, shown + ".content", confirm: true, dryRun: false));
            output.WriteLine(refused.ToString());
            Assert.False(refused.GetProperty("Applied").GetBoolean());
            Assert.Contains("still used", refused.GetProperty("Reason").GetString());

            // Rename (move to a new folder): the region follows.
            var plan = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, shown + ".content", renamed, dryRun: true));
            output.WriteLine(plan.ToString());
            Assert.True(plan.GetProperty("DryRun").GetBoolean());
            var moved = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, shown + ".content", renamed, dryRun: false, confirm: true));
            output.WriteLine(moved.ToString());
            Assert.True(moved.GetProperty("Applied").GetBoolean(), moved.ToString());
            created[0] = renamed;
            var hostFile = Path.Combine(project.ProjectDirectory, HmiPathsInclude(host + ".content"));
            Assert.Equal(renamed, HmiMarkupDocument.Load(hostFile).FindById("Region" + tag)!.GetValue("target-content"));
            Assert.Equal("lists the new path only", moved.GetProperty("Registry").GetProperty("Hmiproj").GetString());

            // Delete the host (not referenced): dry run, then confirmed.
            var dry = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, host + ".content"));
            Assert.True(dry.GetProperty("DryRun").GetBoolean());
            Assert.True(File.Exists(hostFile));
            var deleted = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, host + ".content", confirm: true, dryRun: false));
            output.WriteLine(deleted.ToString());
            Assert.True(deleted.GetProperty("Applied").GetBoolean(), deleted.ToString());
            created.Remove(host + ".content");
            Assert.False(File.Exists(hostFile));
            Assert.Equal("not listed", deleted.GetProperty("Registry").GetProperty("Tchmiconfig").GetString());
            Assert.Equal("not listed", deleted.GetProperty("Registry").GetProperty("Hmiproj").GetString());
            Assert.True(File.Exists(Path.Combine(deleted.GetProperty("Registry").GetProperty("Backup").GetString()!, "files", HmiPathsInclude(host + ".content"))));

            var build = Parse(await HmiLifecycleTools.BuildHmiProject(index, session, safety));
            output.WriteLine(build.ToString());
            Assert.True(build.GetProperty("Applied").GetBoolean());
            Assert.Equal(0, build.GetProperty("Registry").GetProperty("NewErrors").GetArrayLength());

            var packages = Parse(await HmiLifecycleTools.ManageHmiPackages(index, session, safety));
            Assert.Equal("Ide", packages.GetProperty("Mode").GetString());
            Assert.NotEmpty(packages.GetProperty("Packages").EnumerateArray());
        }
        finally
        {
            foreach (var url in created)
                await HmiLifecycleTools.DeleteHmiItem(index, session, safety, url, confirm: true, dryRun: false, force: true);
            if (Directory.Exists(Path.Combine(project.ProjectDirectory, "McpLife")))
                output.WriteLine(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "McpLife", confirm: true, dryRun: false, force: true));
            await session.SaveAllAsync("e2e", CancellationToken.None);
            await session.CloseProjectAsync(CancellationToken.None);
            Environment.SetEnvironmentVariable("TWINCAT_MCP_HMI_TRASH", null);
            try { Directory.Delete(trash, recursive: true); } catch (IOException) { }
        }
    }

    private static string HmiPathsInclude(string url) => url.Replace('/', '\\');

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
