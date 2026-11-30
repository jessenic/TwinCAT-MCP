using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>The authoring tools without an IDE: what they refuse, and the IDE message delta.</summary>
public sealed class HmiAuthoringToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiAuthoring", Guid.NewGuid().ToString("N"));

    public HmiAuthoringToolTests()
    {
        var hmi = Path.Combine(_root, "HMI");
        Directory.CreateDirectory(Path.Combine(hmi, "Properties"));
        Directory.CreateDirectory(Path.Combine(hmi, "Pages"));
        File.WriteAllText(Path.Combine(hmi, "HMI.hmiproj"),
            "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup><Content Include=\"Pages\\Motors.content\" /></ItemGroup></Project>");
        File.WriteAllText(Path.Combine(hmi, "Properties", "tchmiconfig.json"), "{ \"content\": [ \"Pages/Motors.content\" ] }");
        File.WriteAllText(Path.Combine(hmi, "Pages", "Motors.content"),
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n</div>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static SafetyGate Safety(string root)
        => new(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(root, "audit.log"), NullLogger<OperationAuditLog>.Instance));

    [Fact]
    public async Task Files_mode_writes_are_refused_with_what_to_do_and_nothing_changes()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety(_root);
        var page = Path.Combine(_root, "HMI", "Pages", "Motors.content");
        var before = File.ReadAllText(page);

        var created = JsonDocument.Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps"));
        Assert.False(created.RootElement.GetProperty("Applied").GetBoolean());
        Assert.Equal("Files", created.RootElement.GetProperty("Mode").GetString());
        Assert.Contains("ideMode:'files'", created.RootElement.GetProperty("Reason").GetString());
        Assert.False(File.Exists(Path.Combine(_root, "HMI", "Pages", "Pumps.content")));

        using var ops = JsonDocument.Parse("""[{"op":"set","id":"Motors","attributes":{"data-tchmi-zindex":1}}]""");
        await using var browser = new HmiPreviewBrowser();
        var edited = await HmiAuthoringTools.EditHmiPage(index, session, safety, browser, "Pages/Motors.content", [.. ops.RootElement.EnumerateArray()]);
        var text = JsonDocument.Parse(((TextContentBlock)edited.Content[0]).Text).RootElement;
        Assert.False(text.GetProperty("Applied").GetBoolean());
        Assert.Contains("open_xae_project", text.GetProperty("Reason").GetString());

        var written = JsonDocument.Parse(await HmiAuthoringTools.WriteHmiFile(index, session, safety, "Pages/Motors.content", "x", new string('0', 64)));
        Assert.False(written.RootElement.GetProperty("Applied").GetBoolean());

        var config = JsonDocument.Parse(await HmiAuthoringTools.SetHmiProjectConfig(index, session, safety, startupView: "Desktop.view"));
        Assert.False(config.RootElement.GetProperty("Applied").GetBoolean());
        Assert.Equal(before, File.ReadAllText(page));
    }

    [Fact]
    public void Ide_message_delta_lists_only_new_entries_and_new_output()
    {
        var old = new BuildErrorInfo("Error", "Old problem", "HMI", @"C:\x\Pages\A.content", 3);
        var before = new HmiIdeMessages([old], "Line 1\r\n", []);
        var after = new HmiIdeMessages([old, new BuildErrorInfo("Warning", "New problem", "HMI", @"C:\x\Pages\B.content", 0)], "Line 1\r\nAdded Pages/B.content\r\n", []);
        var delta = HmiErrorCollector.Delta(before, after);
        Assert.Equal(["Warning: New problem (B.content)", "TwinCAT HMI: Added Pages/B.content"], delta);
        Assert.Empty(HmiErrorCollector.Delta(after, after));
    }

    [Fact]
    public void Designer_tab_match_accepts_another_spelling_of_the_same_page()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var page = Path.Combine(_root, "HMI", "Pages", "Motors.content");
        var junction = Path.Combine(_root, "HMI_alias");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{Path.Combine(_root, "HMI")}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            p.WaitForExit();
        if (!Directory.Exists(junction))
            return;
        try
        {
            var other = Path.Combine(junction, "Pages", "Motors.content");
            Assert.True(XaeShellSession.SameDocument(page, other));
            Assert.True(XaeShellSession.SameDocument(other, page));
            Assert.False(XaeShellSession.SameDocument(Path.Combine(_root, "HMI", "HMI.hmiproj"), page));
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    [Fact]
    public void A_project_also_open_in_another_XAE_is_not_writable()
    {
        var project = new TwinCatMcp.Hmi.Project.HmiProjectRef("HMI", Path.Combine(_root, "HMI", "HMI.hmiproj"), Path.Combine(_root, "HMI"), null);
        var shared = new HmiTools.HmiContext(project, HmiTools.HmiMode.Ide, "Open in the attached XAE.", null, [], [4242]);
        var target = HmiAuthoringTools.Target(shared);
        Assert.Equal(TwinCatMcp.Hmi.Authoring.HmiWriteMode.IdeShared, target.Mode);
        var coordinator = new TwinCatMcp.Hmi.Authoring.HmiWriteCoordinator(
            new Dictionary<TwinCatMcp.Hmi.Authoring.HmiWriteMode, TwinCatMcp.Hmi.Authoring.IHmiEditorHost>(), (_, _) => { });
        Assert.Contains("4242", coordinator.Refusal(target));
        Assert.Equal(TwinCatMcp.Hmi.Authoring.HmiWriteMode.Ide,
            HmiAuthoringTools.Target(shared with { SharedWithXaeProcessIds = [] }).Mode);
    }

    [Theory]
    [InlineData(XaeShellSession.HmiNewItemKind.View, "TcHmi.Controls.System.TcHmiView")]
    [InlineData(XaeShellSession.HmiNewItemKind.Content, "TcHmi.Controls.System.TcHmiContent")]
    [InlineData(XaeShellSession.HmiNewItemKind.UserControl, "TcHmi.Controls.System.TcHmiUserControl")]
    public void Dry_run_templates_parse_as_one_page(XaeShellSession.HmiNewItemKind kind, string type)
    {
        var page = HmiMarkupDocument.Parse(HmiAuthoringTools.ApproximateTemplate(kind, "Motors"));
        Assert.Equal("Motors", page.Root.Id);
        Assert.Equal(type, page.Root.Type);
        Assert.NotNull(page.Root.EndTagSpan);
    }
}

/// <summary>
/// create_hmi_item and edit_hmi_page against a real XAE on a scratch copy (TWINCAT_E2E=1, TWINCAT_E2E_HMI=&lt;scratch
/// .sln&gt;): the page is created through the IDE and registered, edited through the write protocol (including the
/// tab close and reopen), a stale hash is refused, and the page is deleted again with the registry resync.
/// </summary>
public sealed class HmiAuthoringE2eTests(ITestOutputHelper output) : IAsyncLifetime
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
    public async Task CreateEditConflictAndCleanUp()
    {
        var session = _session!;
        var solution = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")!;
        await session.OpenProjectAsync(solution, CancellationToken.None);
        var project = Assert.Single(await session.ListHmiProjectsAsync(CancellationToken.None));
        using var index = new PlcProjectIndex(Path.GetDirectoryName(solution)!);
        var safety = new SafetyGate(Options.Create(new SafetyOptions()),
            new OperationAuditLog(Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "hmi-e2e-audit.log"), NullLogger<OperationAuditLog>.Instance));
        await using var browser = new HmiPreviewBrowser();

        var name = "McpE2e" + Guid.NewGuid().ToString("N")[..6];
        var url = $"McpTest/{name}.content";
        var file = Path.Combine(project.ProjectDirectory, "McpTest", name + ".content");
        // Views and contents share one id space: the button's id is as unique as the page name.
        var button = "btn" + name;
        using var ops = JsonDocument.Parse("""
            [{"op":"add","type":"TcHmiButton","id":"BUTTON","left":20,"top":20,"width":140,"height":44,"attributes":{"Text":"Start"}},
             {"op":"add","type":"TcHmiTextblock","left":20,"top":80,"width":200,"height":30,"attributes":{"Text":"%s%PLC1.MAIN.bStart%/s%"}}]
            """.Replace("BUTTON", button, StringComparison.Ordinal));
        JsonElement[] Ops(JsonDocument d) => [.. d.RootElement.EnumerateArray()];

        try
        {
            var plan = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", $"McpTest/{name}", 1024, 600, Ops(ops), validate: "warn", dryRun: true));
            output.WriteLine(plan.ToString());
            Assert.Equal("Ide", plan.GetProperty("Mode").GetString());
            Assert.False(plan.GetProperty("Applied").GetBoolean());
            Assert.False(File.Exists(file));

            var created = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", $"McpTest/{name}", 1024, 600, Ops(ops), validate: "warn"));
            output.WriteLine(created.ToString());
            Assert.True(created.GetProperty("Applied").GetBoolean(), created.ToString());
            Assert.True(File.Exists(file));
            Assert.Equal("listed", created.GetProperty("Registry").GetProperty("Hmiproj").GetString());
            Assert.StartsWith("listed", created.GetProperty("Registry").GetProperty("Tchmiconfig").GetString());
            var page = HmiMarkupDocument.Load(file);
            Assert.Equal(3, page.Controls.Count);
            Assert.Equal("1024", page.Root.GetValue("creator-viewport-width"));

            // A second create over the same path is refused before XAE is asked (no overwrite prompt).
            var again = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", $"McpTest/{name}"));
            Assert.False(again.GetProperty("Applied").GetBoolean());

            // Edit with the page open in the designer: the tab is closed, the file written, the tab reopened.
            await session.OpenDocumentAsync(file, CancellationToken.None);
            var hash = created.GetProperty("Sha256").GetString();
            using var edit = JsonDocument.Parse("""[{"op":"set","id":"BUTTON","attributes":{"Text":"Run"}},{"op":"move","id":"BUTTON","left":40}]""".Replace("BUTTON", button, StringComparison.Ordinal));
            var edited = Parse(((TextContentBlock)(await HmiAuthoringTools.EditHmiPage(index, session, safety, browser, url, Ops(edit), hash)).Content[0]).Text);
            output.WriteLine(edited.ToString());
            Assert.True(edited.GetProperty("Applied").GetBoolean(), edited.ToString());
            Assert.Equal("Run", HmiMarkupDocument.Load(file).FindById(button)!.GetValue("Text"));

            // The old hash is stale now: refused as a conflict, file unchanged.
            var stale = Parse(((TextContentBlock)(await HmiAuthoringTools.EditHmiPage(index, session, safety, browser, url, Ops(edit), hash)).Content[0]).Text);
            Assert.True(stale.GetProperty("Conflict").GetBoolean());
            Assert.Equal(edited.GetProperty("Sha256").GetString(), stale.GetProperty("CurrentHash").GetString());
        }
        finally
        {
            if (File.Exists(file))
            {
                await session.WithHmiAsync(automation =>
                {
                    var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
                    ((ITcHmiItem)hmi).DeleteChild($"McpTest\\{name}.content");
                    hmi.ChangeStartupView((string)hmi.GetConfigValue(ConfigFields.StartupView));
                    return 0;
                }, CancellationToken.None);
            }
            await session.SaveAllAsync("e2e", CancellationToken.None);
            await session.CloseProjectAsync(CancellationToken.None);
        }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
