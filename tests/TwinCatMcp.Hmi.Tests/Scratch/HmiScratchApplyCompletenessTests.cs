using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Scratch;

namespace TwinCatMcp.Hmi.Tests.Scratch;

/// <summary>
/// Scratch copies: every change in a copy is either an apply action or a Skipped entry (never dropped silently), and a
/// copy neither reaches the PLC through another extension nor carries user-management secrets.
/// </summary>
public sealed class HmiScratchApplyCompletenessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "ScratchApply", Guid.NewGuid().ToString("N"));
    private readonly HmiScratchStore _store;
    private readonly string _project;

    private const string EventLoggerConfig =
        "{\r\n  \"TARGET_SYSTEMS\": {\r\n    \"Local\": {\r\n      \"ADDRESS\": \"192.168.0.10.1.1\",\r\n      \"ENABLED\": true,\r\n      \"TIMEOUT\": 5000\r\n    },\r\n" +
        "    \"Second\": {\r\n      \"ADDRESS\": \"192.168.0.11.1.1\"\r\n    }\r\n  }\r\n}";

    public HmiScratchApplyCompletenessTests()
    {
        _project = Path.Combine(_root, "repo", "HMI");
        _store = new HmiScratchStore(Path.Combine(_root, "scratch"));
        Write("repo/Demo.sln", "");
        Write("repo/HMI/HMI.hmiproj", "<Project>\r\n  <ItemGroup>\r\n    <Content Include=\"Pages\\Motors.content\" />\r\n  </ItemGroup>\r\n</Project>");
        Write("repo/HMI/packages.config", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<packages>\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" />\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Server.Engineering\" version=\"22.0.1\" />\r\n</packages>");
        Write("repo/HMI/Properties/tchmiconfig.json", "{\r\n  \"startupView\": \"Desktop.view\",\r\n  \"loginPage\": \"Login.html\",\r\n  \"activeTheme\": \"Base\",\r\n  \"content\": [\r\n    {\r\n      \"url\": \"Pages/Motors.content\",\r\n      \"preload\": false,\r\n      \"keepAlive\": false,\r\n      \"loadSync\": false,\r\n      \"preloadBindings\": false\r\n    }\r\n  ]\r\n}");
        Write("repo/HMI/Login.html", "<html></html>");
        Write("repo/HMI/Desktop.view", "<div id=\"Desktop\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\"></div>");
        Write("repo/HMI/Pages/Motors.content", "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"></div>");
        Write("repo/HMI/Server/ADS/ADS.Config.default.json",
            "{\r\n  \"RUNTIMES\": {\r\n    \"PLC1\": {\r\n      \"NETID\": \"192.168.0.10.1.1\",\r\n      \"PORT\": 851,\r\n      \"READ_ONLY\": false\r\n    }\r\n  }\r\n}");
        // The event logger extension as TE2000 writes it: its target system is the PLC's AMS Net ID.
        Write("repo/HMI/Server/TcHmiEventLogger/TcHmiEventLogger.Config.default.json", EventLoggerConfig);
        // TE2000 keeps a remote (publish) profile of every extension config next to the default one.
        Write("repo/HMI/Server/TcHmiUserManagement/TcHmiUserManagement.Config.default.json", "{ \"USERS\": { \"op\": { \"PASSWORD\": \"hash-default\" } } }");
        Write("repo/HMI/Server/TcHmiUserManagement/TcHmiUserManagement.Config.remote.json", "{ \"USERS\": { \"op\": { \"PASSWORD\": \"hash-remote\" } } }");
        Write("repo/HMI/Server/TcHmiUserManagement/TcHmiUserManagement.Storage.json", "{ }");
        Write("repo/Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi/Manifest.json", "{}");
        Write("repo/Packages/Beckhoff.TwinCAT.HMI.Server.Engineering.22.0.1/runtimes/win-x64/native/TcHmiSrv.exe", "");
    }

    public void Dispose()
    {
        foreach (var file in Directory.Exists(_root) ? Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories) : [])
            File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private HmiScratchManifest Copy(string id = "r1", bool noPlc = true) => HmiScratchCopier.Copy(_store, id, Path.Combine(_project, "HMI.hmiproj"), noPlc, out _);

    private static void Edit(string path, string from, string to)
    {
        var text = File.ReadAllText(path);
        Assert.Contains(from, text);
        File.WriteAllText(path, text.Replace(from, to), new UTF8Encoding(false));
    }

    [Fact]
    public void A_tchmiconfig_change_that_is_not_a_setting_is_listed_as_skipped()
    {
        var manifest = Copy();
        Edit(Path.Combine(manifest.ProjectDirectory, "Properties", "tchmiconfig.json"), "\"preload\": false", "\"preload\": true");

        Assert.Contains(HmiScratchDiff.Compute(manifest), c => c.Url == "Properties/tchmiconfig.json");
        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Empty(plan.Actions);
        var skipped = Assert.Single(plan.Skipped);
        Assert.StartsWith("Properties/tchmiconfig.json:", skipped);
        Assert.Contains("content (entries Pages/Motors.content)", skipped);
    }

    [Fact]
    public void Settings_and_the_registry_entries_of_new_pages_are_applied_and_nothing_else_is_reported()
    {
        var manifest = Copy();
        var config = Path.Combine(manifest.ProjectDirectory, "Properties", "tchmiconfig.json");
        File.WriteAllText(Path.Combine(manifest.ProjectDirectory, "Pages", "Pumps.content"), "<div id=\"Pumps\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"></div>");
        // What create_hmi_item writes for the new content, and a new start view: both are reproduced by the plan.
        File.WriteAllText(config, TwinCatMcp.Hmi.Files.HmiFilesRegistry.AddRegistryEntry(File.ReadAllText(config), TwinCatMcp.Hmi.Files.HmiNewItemKind.Content, "Pages/Pumps.content")
            .Replace("\"startupView\": \"Desktop.view\"", "\"startupView\": \"Pages/Pumps.content\""), new UTF8Encoding(false));
        File.WriteAllText(manifest.HmiprojPath, TwinCatMcp.Hmi.Files.HmiFilesRegistry.AddProjectItems(File.ReadAllText(manifest.HmiprojPath), TwinCatMcp.Hmi.Files.HmiNewItemKind.Content, "Pages/Pumps.content"));

        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Equal(["create Pages/Pumps.content", "config Properties/tchmiconfig.json"], plan.Actions.Select(a => $"{a.Kind} {a.Path}").ToArray());
        Assert.Empty(plan.Skipped);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void A_hmiproj_change_beside_a_new_page_is_listed_as_skipped()
    {
        var manifest = Copy();
        File.WriteAllText(Path.Combine(manifest.ProjectDirectory, "Pages", "Pumps.content"), "<div id=\"Pumps\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"></div>");
        Edit(manifest.HmiprojPath, "  </ItemGroup>", "    <Content Include=\"Pages\\Pumps.content\" />\r\n    <Content Include=\"Images\\Logo.svg\" />\r\n  </ItemGroup>");

        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Contains(plan.Actions, a => a.Kind == "create" && a.Path == "Pages/Pumps.content");
        var skipped = Assert.Single(plan.Skipped, s => s.StartsWith("HMI.hmiproj:", StringComparison.Ordinal));
        Assert.Contains(@"Content Images\Logo.svg", skipped);
        Assert.DoesNotContain("Pumps", skipped);
    }

    [Fact]
    public void A_cleared_login_page_is_skipped_not_turned_into_a_config_action_that_would_throw()
    {
        var manifest = Copy();
        Edit(Path.Combine(manifest.ProjectDirectory, "Properties", "tchmiconfig.json"), "\"loginPage\": \"Login.html\"", "\"loginPage\": \"\"");

        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.DoesNotContain(plan.Actions, a => a.Kind == "config");
        Assert.Contains(plan.Skipped, s => s.Contains("loginPage is cleared", StringComparison.Ordinal));
        // Only the cleared login page differs, so there is no second (residue) entry for it.
        Assert.Single(plan.Skipped);
    }

    [Fact]
    public void The_event_logger_target_systems_are_disabled_in_every_copy()
    {
        foreach (var noPlc in new[] { true, false })
        {
            var manifest = Copy(noPlc ? "e1" : "e2", noPlc);
            var path = Path.Combine(manifest.ProjectDirectory, "Server", "TcHmiEventLogger", "TcHmiEventLogger.Config.default.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var target in doc.RootElement.GetProperty("TARGET_SYSTEMS").EnumerateObject())
                Assert.False(target.Value.GetProperty("ENABLED").GetBoolean(), $"{target.Name} is still enabled (noPlc={noPlc}).");
        }
        Assert.Equal(EventLoggerConfig, File.ReadAllText(Path.Combine(_project, "Server", "TcHmiEventLogger", "TcHmiEventLogger.Config.default.json")));
        Assert.Equal(EventLoggerConfig.Replace("\"ENABLED\": true", "\"ENABLED\": false")
                .Replace("\"ADDRESS\": \"192.168.0.11.1.1\"", "\"ADDRESS\": \"192.168.0.11.1.1\",\r\n      \"ENABLED\": false"),
            HmiScratchCopier.DisableTargetSystems(EventLoggerConfig, out var targets));
        Assert.Equal(2, targets);
    }

    [Fact]
    public void Every_user_management_profile_and_the_user_storage_are_left_out()
    {
        var manifest = Copy();
        var folder = Path.Combine(manifest.ProjectDirectory, "Server", "TcHmiUserManagement");
        Assert.False(File.Exists(Path.Combine(folder, "TcHmiUserManagement.Config.default.json")));
        Assert.False(File.Exists(Path.Combine(folder, "TcHmiUserManagement.Config.remote.json")));
        Assert.False(File.Exists(Path.Combine(folder, "TcHmiUserManagement.Storage.json")));
        Assert.True(HmiScratchCopier.IsExcluded("Server/TcHmiUserManagement/TcHmiUserManagement.Config.remote.json"));
        Assert.False(HmiScratchCopier.IsExcluded("Server/TcHmiEventLogger/TcHmiEventLogger.Config.default.json"));
    }
}
