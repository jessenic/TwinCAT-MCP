using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Files mode against the IDE (TWINCAT_E2E=1, TWINCAT_E2E_HMI=&lt;scratch .sln&gt;): for a view, a content and a user
/// control in a new folder, the .hmiproj and tchmiconfig.json texts Files mode plans from the files before the add
/// must equal what TE2000 writes when the same item is added in Ide mode (the engineering port lines the IDE rewrites
/// when its port is busy are left out of the comparison). The items are deleted again with the registry resync.
/// </summary>
public sealed partial class HmiFilesModeE2eTests(ITestOutputHelper output) : IAsyncLifetime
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

    [GeneratedRegex(@"^\s*<HmiCommunicationServer(Auth)?Port>.*\r?\n", RegexOptions.Multiline)]
    private static partial Regex PortLines();

    [HmiE2eFact]
    public async Task Files_mode_registry_output_equals_the_IDE_output()
    {
        var session = _session!;
        var solution = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")!;
        await session.OpenProjectAsync(solution, CancellationToken.None);
        var project = Assert.Single(await session.ListHmiProjectsAsync(CancellationToken.None));
        using var index = new PlcProjectIndex(Path.GetDirectoryName(solution)!);
        var safety = new SafetyGate(Options.Create(new SafetyOptions()),
            new OperationAuditLog(Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "hmi-e2e-audit.log"), NullLogger<OperationAuditLog>.Instance));
        var directory = project.ProjectDirectory;
        var hmiproj = Directory.EnumerateFiles(directory, "*.hmiproj").Single();
        var config = Path.Combine(directory, "Properties", "tchmiconfig.json");
        var folder = "McpFiles" + Guid.NewGuid().ToString("N")[..6];
        var items = new[]
        {
            // A view at the root: AddView of "Folder\Name" in a folder wrote "Name.view.view" (TE2000 14.19.60.1).
            ("view", $"Conveyor{folder[^6..]}", ".view", HmiNewItemKind.View),
            ("content", $"{folder}/Pumps", ".content", HmiNewItemKind.Content),
            ("usercontrol", $"{folder}/Valve", ".usercontrol", HmiNewItemKind.UserControl),
        };
        // TWINCAT_E2E_HMI_CAPTURE=<folder>: also write what the IDE wrote for the new items (only their own files and
        // registry entries, with the random folder renamed "Machines") as golden fixtures for the unit tests.
        var capture = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI_CAPTURE");
        void Capture(string name, byte[] bytes)
        {
            if (string.IsNullOrEmpty(capture))
                return;
            Directory.CreateDirectory(capture);
            File.WriteAllBytes(Path.Combine(capture, name), bytes);
        }
        string Neutral(string text) => text.Replace(folder, "Machines", StringComparison.Ordinal).Replace("Conveyor" + folder[^6..], "Conveyor", StringComparison.Ordinal);

        var created = new List<string>();
        try
        {
            // Files mode must also see that the IDE has the solution open without asking a server: from its window title.
            var xae = await session.GetXaeProcessIdAsync(CancellationToken.None);
            var holders = HmiXaeHolders.Find(null, directory);
            output.WriteLine($"XAE {xae}; holders: {string.Join(", ", holders.Select(h => $"{h.ProcessId} {h.Name} {h.Evidence}"))}");
            Assert.Contains(holders, h => h.ProcessId == xae);

            foreach (var (kind, path, extension, filesKind) in items)
            {
                var plan = HmiFilesRegistry.PlanCreate(directory, hmiproj, filesKind, path + extension);
                var result = JsonDocument.Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, kind, path)).RootElement;
                output.WriteLine(result.ToString());
                Assert.True(result.GetProperty("Applied").GetBoolean(), result.ToString());
                created.Add(path + extension);
                var hmiprojAfter = File.ReadAllText(hmiproj);
                var configAfter = File.ReadAllText(config);
                Assert.Equal(PortLines().Replace(plan[0].NewText, ""), PortLines().Replace(hmiprojAfter, ""));
                Assert.Equal(plan[1].NewText, configAfter);

                // The page (and a user control's JSON) byte for byte as Files mode writes them: template, encoding, no BOM, line ends.
                var name = Path.GetFileName(path);
                var fixtureName = Neutral(name);
                var pagePath = Path.Combine(directory, (path + extension).Replace('/', '\\'));
                var pageBytes = File.ReadAllBytes(pagePath);
                var expectedPage = TwinCatMcp.Hmi.Authoring.HmiFileText.ForNewFile(HmiItemTemplates.Page(filesKind, name)).Encode(HmiItemTemplates.Page(filesKind, name));
                Assert.Equal(System.Text.Encoding.UTF8.GetString(expectedPage), System.Text.Encoding.UTF8.GetString(pageBytes));
                Assert.Equal(expectedPage, pageBytes);
                Capture(fixtureName + extension, System.Text.Encoding.UTF8.GetBytes(Neutral(System.Text.Encoding.UTF8.GetString(pageBytes))));
                var projectText = HmiProjectFileText.Parse(hmiprojAfter);
                var includes = new List<string> { (path + extension).Replace('/', '\\') };
                if (filesKind == HmiNewItemKind.UserControl)
                {
                    var jsonPath = pagePath + ".json";
                    var jsonBytes = File.ReadAllBytes(jsonPath);
                    var packages = TwinCatMcp.Hmi.Catalog.HmiPackages.Read(directory);
                    var framework = packages.Find(TwinCatMcp.Hmi.Catalog.HmiPackages.FrameworkId)!;
                    var runtime = Path.Combine(framework.Directory ?? Path.Combine(packages.PackagesFolder!, $"{framework.Id}.{framework.Version}"), "runtimes", TwinCatMcp.Hmi.Catalog.HmiPackages.RuntimeFolder);
                    var expectedJson = TwinCatMcp.Hmi.Authoring.HmiFileText.ForNewFile("").Encode(HmiItemTemplates.UserControlConfig(jsonPath, runtime));
                    Assert.Equal(System.Text.Encoding.UTF8.GetString(expectedJson), System.Text.Encoding.UTF8.GetString(jsonBytes));
                    Assert.Equal(expectedJson, jsonBytes);
                    Capture(fixtureName + extension + ".json", System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(jsonBytes)
                        .Replace(framework.Version, "14.4.5", StringComparison.Ordinal)));
                    includes.Add(includes[0] + ".json");
                }
                // The registry elements the IDE wrote for this item, exactly as in the file (indent through end tag).
                var elements = new System.Text.StringBuilder();
                foreach (var include in path.Contains('/') ? includes.Prepend(folder + "\\") : includes)
                {
                    if (projectText.Find(include) is { } element)
                        elements.Append(element.Indent).Append(hmiprojAfter[element.Start..element.End]).Append("\r\n");
                }
                Capture(fixtureName + ".hmiproj-items.txt", System.Text.Encoding.UTF8.GetBytes(Neutral(elements.ToString())));
                var json = HmiJsonText.Parse(configAfter);
                if (json.Find(HmiFilesRegistry.RegistryKey(filesKind)) is HmiJsonArray array
                    && array.Items.FirstOrDefault(e => e is HmiJsonObject o && o["url"] is HmiJsonScalar { StringValue: { } u } && u == path + extension) is { } entry)
                {
                    var lineStart = configAfter.LastIndexOf('\n', entry.Start) + 1;
                    Capture(fixtureName + ".tchmiconfig-entry.txt", System.Text.Encoding.UTF8.GetBytes(Neutral(configAfter[lineStart..entry.End])));
                }
            }
        }
        finally
        {
            await session.WithHmiAsync(automation =>
            {
                var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
                foreach (var url in created)
                    ((ITcHmiItem)hmi).DeleteChild(url.Replace('/', '\\'));
                if (created.Count > 0)
                    ((ITcHmiItem)hmi).DeleteChild(folder);
                hmi.ChangeStartupView((string)hmi.GetConfigValue(ConfigFields.StartupView));
                return 0;
            }, CancellationToken.None);
            await session.SaveAllAsync("e2e", CancellationToken.None);
            await session.CloseProjectAsync(CancellationToken.None);
        }
    }
}
