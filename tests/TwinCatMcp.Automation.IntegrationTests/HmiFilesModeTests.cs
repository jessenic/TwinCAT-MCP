using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>The authoring tools in Files mode (ideMode:'files'), on a project no IDE has open.</summary>
public sealed class HmiFilesModeToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiFiles", Guid.NewGuid().ToString("N"));
    private string Hmi => Path.Combine(_root, "HMI");

    private const string Hmiproj =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\r\n  <ItemGroup>\r\n" +
        "    <Folder Include=\"Pages\" />\r\n" +
        "    <Content Include=\"Desktop.view\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
        "    <Content Include=\"Pages\\Motors.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n" +
        "  </ItemGroup>\r\n</Project>";

    private const string Config =
        "{\r\n  \"startupView\": \"Desktop.view\",\r\n  \"loginPage\": \"\",\r\n  \"activeTheme\": \"Base\",\r\n  \"themes\": {\r\n    \"Base\": {\r\n      \"resources\": []\r\n    }\r\n  },\r\n" +
        "  \"userControls\": [],\r\n  \"content\": [\r\n    {\r\n      \"url\": \"Pages/Motors.content\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"loadSync\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ],\r\n" +
        "  \"views\": [\r\n    {\r\n      \"url\": \"Desktop.view\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ]\r\n}";

    public HmiFilesModeToolTests()
    {
        Directory.CreateDirectory(Path.Combine(Hmi, "Properties"));
        Directory.CreateDirectory(Path.Combine(Hmi, "Pages"));
        File.WriteAllText(Path.Combine(_root, "Demo.sln"), "");
        File.WriteAllText(Path.Combine(Hmi, "HMI.hmiproj"), Hmiproj);
        File.WriteAllText(Path.Combine(Hmi, "packages.config"), "<packages>\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" />\r\n</packages>");
        File.WriteAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json"), Config);
        File.WriteAllText(Path.Combine(Hmi, "Desktop.view"), "<div\r\n  id=\"Desktop\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\"\r\n></div>\r\n");
        File.WriteAllText(Path.Combine(Hmi, "Pages", "Motors.content"),
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\" data-tchmi-width=\"800\" data-tchmi-height=\"600\">\r\n\r\n</div>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static SafetyGate Safety(string root)
        => new(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(root, "audit.log"), NullLogger<OperationAuditLog>.Instance));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Files_mode_creates_registers_edits_and_sets_settings_without_an_IDE()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety(_root);
        var project = Path.Combine(Hmi, "HMI.hmiproj");

        // Without ideMode the project stays unwritable, with a pointer to Files mode.
        var refused = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps", project: project));
        Assert.False(refused.GetProperty("Applied").GetBoolean());
        Assert.Contains("ideMode:'files'", refused.GetProperty("Reason").GetString());
        await Assert.ThrowsAsync<ArgumentException>(() => HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps", ideMode: "disk", project: project));

        var dry = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps", 640, 480, ideMode: "files", dryRun: true, project: project));
        Assert.True(dry.GetProperty("DryRun").GetBoolean());
        Assert.Equal(3, dry.GetProperty("Files").GetArrayLength());
        Assert.False(File.Exists(Path.Combine(Hmi, "Pages", "Pumps.content")));
        Assert.Equal(Hmiproj, File.ReadAllText(project));

        var created = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps", 640, 480, ideMode: "files", project: project));
        Assert.True(created.GetProperty("Applied").GetBoolean(), created.ToString());
        Assert.Equal("Files", created.GetProperty("Mode").GetString());
        Assert.Equal("listed", created.GetProperty("Registry").GetProperty("Hmiproj").GetString());
        Assert.Equal("listed in content", created.GetProperty("Registry").GetProperty("Tchmiconfig").GetString());
        var page = File.ReadAllText(Path.Combine(Hmi, "Pages", "Pumps.content"));
        Assert.Contains("data-tchmi-width=\"640\"", page);
        Assert.Contains("<Content Include=\"Pages\\Motors.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n    <Content Include=\"Pages\\Pumps.content\">\r\n      <SubType>Content</SubType>\r\n    </Content>\r\n  </ItemGroup>",
            File.ReadAllText(project));
        Assert.Contains("\"url\": \"Pages/Pumps.content\"", File.ReadAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json")));

        var again = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Pages/Pumps", ideMode: "files", project: project));
        Assert.False(again.GetProperty("Applied").GetBoolean());
        Assert.Contains("already exists", again.GetProperty("Reason").GetString());

        // A user control brings its JSON with the $schema of the pinned framework.
        var control = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "usercontrol", "Controls/Gauge", ideMode: "files", project: project));
        Assert.True(control.GetProperty("Applied").GetBoolean(), control.ToString());
        Assert.Contains("./../../Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi/Schema/UserControlConfig.Schema.json",
            File.ReadAllText(Path.Combine(Hmi, "Controls", "Gauge.usercontrol.json")));
        Assert.Contains("<Folder Include=\"Controls\\\" />", File.ReadAllText(project));

        // edit_hmi_page and write_hmi_file go through the same protocol, with no tabs to close.
        using var ops = JsonDocument.Parse("""[{"op":"set","id":"Pumps","attributes":{"data-tchmi-zindex":2}}]""");
        await using var browser = new HmiPreviewBrowser();
        var edited = await HmiAuthoringTools.EditHmiPage(index, session, safety, browser, "Pages/Pumps.content", [.. ops.RootElement.EnumerateArray()],
            expectedHash: created.GetProperty("Sha256").GetString(), ideMode: "files", project: project);
        var editResult = Parse(((TextContentBlock)edited.Content[0]).Text);
        Assert.True(editResult.GetProperty("Applied").GetBoolean(), editResult.ToString());
        Assert.Contains("data-tchmi-zindex=\"2\"", File.ReadAllText(Path.Combine(Hmi, "Pages", "Pumps.content")));

        var current = TwinCatMcp.Hmi.Authoring.HmiFileText.Read(Path.Combine(Hmi, "Pages", "Motors.content")).Sha256;
        var written = Parse(await HmiAuthoringTools.WriteHmiFile(index, session, safety, "Pages/Motors.content",
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\" data-tchmi-width=\"900\" data-tchmi-height=\"600\">\r\n\r\n</div>", current,
            ideMode: "files", project: project));
        Assert.True(written.GetProperty("Applied").GetBoolean(), written.ToString());

        // Settings are written into tchmiconfig.json in place; locale is refused (it lives elsewhere).
        var config = Parse(await HmiAuthoringTools.SetHmiProjectConfig(index, session, safety, startupView: "Desktop.view", loginPage: "Pages/Pumps.content", ideMode: "files", project: project));
        Assert.True(config.GetProperty("Applied").GetBoolean(), config.ToString());
        Assert.Contains("\"loginPage\": \"Pages/Pumps.content\"", File.ReadAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json")));
        var locale = Parse(await HmiAuthoringTools.SetHmiProjectConfig(index, session, safety, locale: "en", ideMode: "files", project: project));
        Assert.False(locale.GetProperty("Applied").GetBoolean());
    }

    [Fact]
    public async Task Read_hmi_page_source_reads_the_non_page_files_write_hmi_file_writes_and_its_hash_fits()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety(_root);
        var project = Path.Combine(Hmi, "HMI.hmiproj");
        Directory.CreateDirectory(Path.Combine(Hmi, "Controls"));
        Directory.CreateDirectory(Path.Combine(Hmi, "Server"));
        File.WriteAllText(Path.Combine(Hmi, "Controls", "Gauge.usercontrol.json"), "{\r\n  \"parameters\": []\r\n}");
        File.WriteAllText(Path.Combine(Hmi, "Server", "Secret.json"), "{\"key\":\"x\"}");

        var read = Parse(await HmiTools.ReadHmiPage(index, session, "Controls/Gauge.usercontrol.json", "source", project: project));
        Assert.Equal("Controls/Gauge.usercontrol.json", read.GetProperty("File").GetString());
        Assert.Equal("DependentJson", read.GetProperty("Kind").GetString());
        Assert.Contains("\"parameters\"", read.GetProperty("Source").GetString());

        // The hash is the one write_hmi_file checks.
        var written = Parse(await HmiAuthoringTools.WriteHmiFile(index, session, safety, "Controls/Gauge.usercontrol.json",
            "{\r\n  \"parameters\": [ ]\r\n}", read.GetProperty("Sha256").GetString()!, ideMode: "files", project: project));
        Assert.True(written.GetProperty("Applied").GetBoolean(), written.ToString());

        // Only format=source, and never a never-written path such as Server/**.
        await Assert.ThrowsAsync<ArgumentException>(() => HmiTools.ReadHmiPage(index, session, "Controls/Gauge.usercontrol.json", project: project));
        await Assert.ThrowsAsync<ArgumentException>(() => HmiTools.ReadHmiPage(index, session, "Server/Secret.json", "source", project: project));
        await Assert.ThrowsAsync<ArgumentException>(() => HmiTools.ReadHmiPage(index, session, "../Demo.sln", "source", project: project));
    }

    [Fact]
    public async Task A_create_that_fails_part_way_puts_every_file_back_and_can_be_retried()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        var safety = Safety(_root);
        var project = Path.Combine(Hmi, "HMI.hmiproj");
        var configPath = Path.Combine(Hmi, "Properties", "tchmiconfig.json");

        // tchmiconfig.json is written last and is locked (an editor or a virus scanner): the page and the .hmiproj
        // were already written when that fails, and must be undone.
        JsonElement failed;
        using (new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            failed = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Machines/Pumps", ideMode: "files", project: project));
        Assert.False(failed.GetProperty("Applied").GetBoolean(), failed.ToString());
        Assert.Contains("put back", failed.GetProperty("Reason").GetString());
        Assert.False(failed.TryGetProperty("MayHaveApplied", out var may) && may.ValueKind == JsonValueKind.True, failed.ToString());
        Assert.False(File.Exists(Path.Combine(Hmi, "Machines", "Pumps.content")));
        Assert.False(Directory.Exists(Path.Combine(Hmi, "Machines")));
        Assert.Equal(Hmiproj, File.ReadAllText(project));
        Assert.Equal(Config, File.ReadAllText(configPath));

        var retried = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, "content", "Machines/Pumps", ideMode: "files", project: project));
        Assert.True(retried.GetProperty("Applied").GetBoolean(), retried.ToString());
    }

    [Fact]
    public void Look_defaults_to_designer_outside_scratch_and_runtime_on_scratch()
    {
        Assert.Equal(HmiPreviewLook.Designer, HmiPreviewTools.ParseLook(null, scratch: false));
        Assert.Equal(HmiPreviewLook.Runtime, HmiPreviewTools.ParseLook(null, scratch: true));
        Assert.Equal(HmiPreviewLook.Designer, HmiPreviewTools.ParseLook("Designer", scratch: true));
        Assert.Throws<ArgumentException>(() => HmiPreviewTools.ParseLook("live", scratch: true));
    }
}
