using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The import and export tools refuse bad input before XAE is called. The session has no solution open, so any
/// COM call would fail; these checks never get that far.
/// </summary>
public sealed class PlcImportExportToolTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"plc-import-export-{Guid.NewGuid():N}");
    private StaThreadDispatcher? _dispatcher;
    private XaeShellSession? _session;
    private SafetyGate? _gate;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _dispatcher = new StaThreadDispatcher();
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        _gate = new SafetyGate(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_directory, "audit.jsonl"), NullLogger<OperationAuditLog>.Instance));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _session!.DisposeAsync();
        _dispatcher!.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private const string Project = "TIPC^Plc1^Plc1 Project";

    [Fact]
    public async Task Export_refuses_a_dotted_tree_path_and_an_existing_file_before_xae()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_directory, "export.xml");

        using var dotted = JsonDocument.Parse(await AutomationTools.ExportPlcObject(_session!, _gate!, $"{Project}^POUs^FB.Sample", target, dryRun: true));
        Assert.False(dotted.RootElement.GetProperty("Succeeded").GetBoolean());
        Assert.False(dotted.RootElement.GetProperty("Applied").GetBoolean());
        Assert.Contains("FB.Sample", dotted.RootElement.GetProperty("Error").GetString());

        File.WriteAllText(target, "<project/>");
        using var existing = JsonDocument.Parse(await AutomationTools.ExportPlcObject(_session!, _gate!, $"{Project}^POUs^FB_Sample", target));
        Assert.False(existing.RootElement.GetProperty("Applied").GetBoolean());
        Assert.Contains("overwrite=true", existing.RootElement.GetProperty("Error").GetString());
        Assert.Equal("<project/>", File.ReadAllText(target));

        using var source = JsonDocument.Parse(await AutomationTools.ExportPlcObject(_session!, _gate!, $"{Project}^POUs^FB_Sample", Path.Combine(_directory, "FB_Sample.TcPOU"), overwrite: true));
        Assert.Contains("TwinCAT file extension", source.RootElement.GetProperty("Error").GetString());
    }

    [Fact]
    public async Task Import_refuses_a_file_that_is_not_plcopen_before_xae()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.Combine(_directory, "not-plcopen.xml");
        File.WriteAllText(file, "<TcPlcObject/>");
        foreach (var dryRun in new[] { true, false })
        {
            using var json = JsonDocument.Parse(await AutomationTools.ImportPlcObject(_session!, _gate!, Project, file, dryRun));
            Assert.False(json.RootElement.GetProperty("Succeeded").GetBoolean());
            Assert.False(json.RootElement.GetProperty("Applied").GetBoolean());
            Assert.Contains("not a PLCopen XML file", json.RootElement.GetProperty("Error").GetString());
        }
    }

    [Fact]
    public async Task Native_import_dry_run_runs_the_file_check()
    {
        if (!OperatingSystem.IsWindows()) return;
        var good = Path.Combine(_directory, "FB_Good.TcPOU");
        File.WriteAllText(good, """<?xml version="1.0" encoding="utf-8"?><TcPlcObject><POU Name="FB_Good" Id="{11111111-2222-3333-4444-555555555555}"><Declaration><![CDATA[FUNCTION_BLOCK FB_Good]]></Declaration></POU></TcPlcObject>""");
        var bad = Path.Combine(_directory, "FB_Bad.TcPOU");
        File.WriteAllText(bad, """<?xml version="1.0" encoding="utf-8"?><TcPlcObject><POU Name="FB_Other"><Declaration><![CDATA[]]></Declaration></POU></TcPlcObject>""");
        Directory.CreateDirectory(Path.Combine(_directory, "empty-index"));
        using var index = new PlcProjectIndex(Path.Combine(_directory, "empty-index"));

        using var passed = JsonDocument.Parse(await ConfigurationTools.ImportPlcSourceFiles(_session!, _gate!, index, Project, [good], dryRun: true));
        Assert.True(passed.RootElement.GetProperty("DryRun").GetBoolean());
        Assert.True(passed.RootElement.GetProperty("Succeeded").GetBoolean(), passed.RootElement.GetProperty("Error").GetString());
        Assert.False(passed.RootElement.GetProperty("Applied").GetBoolean());

        using var failed = JsonDocument.Parse(await ConfigurationTools.ImportPlcSourceFiles(_session!, _gate!, index, Project, [good, bad], dryRun: true));
        Assert.False(failed.RootElement.GetProperty("Succeeded").GetBoolean());
        var error = failed.RootElement.GetProperty("Error").GetString()!;
        Assert.Contains("FB_Bad.TcPOU", error);
        Assert.Contains("no Id", error);
        Assert.Contains("differs from the file name", error);

        // A real import with a failing file stops before XAE as well.
        using var refused = JsonDocument.Parse(await ConfigurationTools.ImportPlcSourceFiles(_session!, _gate!, index, Project, [bad]));
        Assert.False(refused.RootElement.GetProperty("Applied").GetBoolean());
        Assert.False(refused.RootElement.GetProperty("MayHaveApplied").GetBoolean());
        Assert.Contains("Nothing was imported", refused.RootElement.GetProperty("Error").GetString());
    }
}
