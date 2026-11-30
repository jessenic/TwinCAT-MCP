using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>Runs only with TWINCAT_E2E=1 and TWINCAT_E2E_HMI_STARTER=&lt;empty scratch folder&gt;.</summary>
public sealed class HmiStarterE2eFactAttribute : FactAttribute
{
    public HmiStarterE2eFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TWINCAT_E2E") != "1" || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI_STARTER")))
            Skip = "Set TWINCAT_E2E=1 and TWINCAT_E2E_HMI_STARTER=<empty scratch folder> to create a TE2000 starter project (ES module scripts) and add a function to it.";
    }
}

/// <summary>
/// A new TE2000 starter project (tsconfig module ES2022) created from the installed project template in a launched
/// XAE, then create_hmi_function on it: the ES module style end to end. The template runs TE2000's wizard
/// extension; a dialog it raises is reported (never answered) and the launched XAE is ended.
/// </summary>
public sealed class HmiStarterProjectE2eTests(ITestOutputHelper output) : IAsyncLifetime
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

    [HmiStarterE2eFact]
    public async Task StarterProjectGetsAnEsModuleFunction()
    {
        var session = _session!;
        var folder = Path.GetFullPath(Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI_STARTER")!);
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(), $"{folder} must be empty or missing.");
        var template = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"Beckhoff\TwinCAT\Functions\TE2000-HMI-Engineering\Templates\ProjectTemplates\TcXaeShell\StarterPrj_PackagesConfig\StarterPrj.vstemplate");
        Assert.True(File.Exists(template), template);

        await session.CreateXaeSolutionAsync(Path.Combine(folder, "Starter.sln"), CancellationToken.None);
        var projectDirectory = Path.Combine(folder, "StarterHmi");
        try
        {
            try
            {
                await session.WithIdeWatchAsync<object?>(dte =>
                {
                    dte.Solution.AddFromTemplate(template, projectDirectory + Path.DirectorySeparatorChar, "StarterHmi", false);
                    dte.Solution.SaveAs(Path.Combine(folder, "Starter.sln"));
                    return null;
                }, CancellationToken.None);
            }
            catch (HmiIdeBlockedException blocked)
            {
                output.WriteLine($"The project template raised a dialog: {string.Join(" | ", blocked.Dialogs.Select(d => $"{d.Title}: {d.Text} [{string.Join(", ", d.Buttons)}]"))}");
                output.WriteLine(await session.TerminateOwnedXaeAsync(CancellationToken.None));
                throw;
            }
            var project = Assert.Single(await session.ListHmiProjectsAsync(CancellationToken.None));
            output.WriteLine($"Created {project.Name} in {project.ProjectDirectory}, ready={project.IsReady}");

            using var index = new PlcProjectIndex(folder);
            var safety = new SafetyGate(Options.Create(new SafetyOptions()),
                new OperationAuditLog(Path.Combine(folder, "audit.log"), NullLogger<OperationAuditLog>.Instance));
            using var args = JsonDocument.Parse("""[{"name":"value","type":"Number"}]""");
            var created = JsonDocument.Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return value.toFixed(1) + ' m/min';",
                arguments: [.. args.RootElement.EnumerateArray()], returnType: "String", refreshDesigner: true)).RootElement;
            output.WriteLine(created.ToString());
            Assert.True(created.GetProperty("Applied").GetBoolean(), created.ToString());
            Assert.Contains("EsModule", File.ReadAllText(Path.Combine(project.ProjectDirectory, "Functions", "FormatSpeed.function.json")));
            Assert.Equal(0, created.GetProperty("Compile").GetProperty("Errors").GetInt32());
            Assert.Equal("200", created.GetProperty("Registry").GetProperty("Http").GetString());
            // The IDE registers the .js as EsModule only with IncludeAs=JavascriptModule, which the tool sets.
            Assert.Equal("lists Functions/FormatSpeed.js as EsModule", created.GetProperty("Registry").GetProperty("DependencyFiles").GetString());
        }
        finally
        {
            try { await session.SaveAllAsync("e2e", CancellationToken.None); } catch (Exception ex) { output.WriteLine("save: " + ex.Message); }
            try { await session.CloseProjectAsync(CancellationToken.None); } catch (Exception ex) { output.WriteLine("close: " + ex.Message); }
        }
    }
}
