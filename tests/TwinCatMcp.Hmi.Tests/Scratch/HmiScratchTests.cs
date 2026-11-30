using System.Text;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Scratch;

namespace TwinCatMcp.Hmi.Tests.Scratch;

/// <summary>Scratch copies: what is copied and left out, the ADS edit, the baseline diff, the apply plan, the server command.</summary>
public sealed class HmiScratchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "Scratch", Guid.NewGuid().ToString("N"));
    private readonly HmiScratchStore _store;
    private readonly string _project;

    private const string AdsConfig = "{\r\n    \"RUNTIMES\": {\r\n        \"PLC1\": {\r\n            \"ENABLED\": true,\r\n            \"NETID\": \"192.168.0.10.1.1\",\r\n            \"PORT\": 851,\r\n            \"READ_ONLY\": false\r\n        },\r\n        \"PLC2\": {\r\n            \"NETID\": \"192.168.0.11.1.1\"\r\n        }\r\n    }\r\n}";

    public HmiScratchTests()
    {
        var solution = Path.Combine(_root, "repo");
        _project = Path.Combine(solution, "HMI");
        _store = new HmiScratchStore(Path.Combine(_root, "scratch"));
        Write("repo/Demo.sln", "");
        Write("repo/HMI/HMI.hmiproj", "<Project>\r\n  <PropertyGroup>\r\n    <ProjectGuid>aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee</ProjectGuid>\r\n  </PropertyGroup>\r\n  <ItemGroup>\r\n    <Content Include=\"Pages\\Motors.content\" />\r\n  </ItemGroup>\r\n</Project>");
        Write("repo/HMI/HMI.hmiproj.user", "user settings");
        Write("repo/HMI/packages.config", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<packages>\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" />\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Server.Engineering\" version=\"22.0.1\" />\r\n</packages>");
        Write("repo/HMI/Properties/tchmiconfig.json", "{\r\n  \"startupView\": \"Desktop.view\",\r\n  \"loginPage\": \"\",\r\n  \"activeTheme\": \"Base\",\r\n  \"content\": []\r\n}");
        Write("repo/HMI/Properties/tchmipublish.config.json", "{ \"publish\": \"secret-ish\" }");
        Write("repo/HMI/Desktop.view", "<div id=\"Desktop\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\"></div>");
        Write("repo/HMI/Pages/Motors.content", "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"></div>");
        Write("repo/HMI/Server/ADS/ADS.Config.default.json", AdsConfig);
        Write("repo/HMI/Server/TcHmiUserManagement/TcHmiUserManagement.Config.default.json", "{ \"USERS\": {} }");
        Write("repo/HMI/bin/out.js", "build output");
        Write("repo/HMI/.engineering_servers/HMI/TcHmiSrv.lock", "");
        Write("repo/Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi/Manifest.json", "{}");
        Write("repo/Packages/Beckhoff.TwinCAT.HMI.Framework.14.0.0/old.txt", "an older version that is not pinned");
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

    private HmiScratchManifest Copy(string id = "t1", bool noPlc = true)
        => HmiScratchCopier.Copy(_store, id, Path.Combine(_project, "HMI.hmiproj"), noPlc, out _);

    [Fact]
    public void The_copy_leaves_out_secrets_build_output_and_unpinned_packages()
    {
        var manifest = Copy();
        var copy = manifest.ProjectDirectory;
        Assert.Equal(Path.Combine(_store.Root, "t1", "HMI"), copy);
        Assert.True(File.Exists(Path.Combine(copy, "Pages", "Motors.content")));
        Assert.False(File.Exists(Path.Combine(copy, "Properties", "tchmipublish.config.json")));
        Assert.False(File.Exists(Path.Combine(copy, "Server", "TcHmiUserManagement", "TcHmiUserManagement.Config.default.json")));
        Assert.False(File.Exists(Path.Combine(copy, "HMI.hmiproj.user")));
        Assert.False(Directory.Exists(Path.Combine(copy, "bin")));
        Assert.False(Directory.Exists(Path.Combine(copy, ".engineering_servers")));

        var packages = Path.Combine(_store.Root, "t1", "Packages");
        Assert.Equal(["Beckhoff.TwinCAT.HMI.Framework.14.4.5", "Beckhoff.TwinCAT.HMI.Server.Engineering.22.0.1"],
            Directory.GetDirectories(packages).Select(Path.GetFileName).Order().ToArray());
        Assert.True(File.GetAttributes(Path.Combine(packages, "Beckhoff.TwinCAT.HMI.Framework.14.4.5", "runtimes", "native1.12-tchmi", "Manifest.json")).HasFlag(FileAttributes.ReadOnly));

        // The baseline has every project file but none under Server/.
        Assert.Contains("Pages/Motors.content", manifest.Baseline.Keys);
        Assert.DoesNotContain(manifest.Baseline.Keys, k => k.StartsWith("Server/", StringComparison.Ordinal));
        var loaded = _store.Load("t1")!;
        Assert.Equal(manifest.ProjectDirectory, loaded.ProjectDirectory);
        Assert.Equal(manifest.Baseline.Count, loaded.Baseline.Count);
        Assert.Equal(manifest.Id, _store.FindByProjectDirectory(copy)!.Id);
        Assert.Null(_store.FindByProjectDirectory(_project));
        Assert.True(_store.TryResolveProject("scratch:t1", out var hmiproj));
        Assert.Equal(manifest.HmiprojPath, hmiproj);
        Assert.False(_store.TryResolveProject(_project, out _));
        Assert.Throws<ArgumentException>(() => _store.TryResolveProject("scratch:nope", out _));

        var solution = File.ReadAllText(manifest.SolutionPath!);
        Assert.Contains("Project(\"{FE7A1B72-C5B7-4D7C-BB7D-76384D4DE8E1}\") = \"HMI\", \"HMI\\HMI.hmiproj\", \"{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}\"", solution);

        _store.Delete("t1");
        Assert.False(Directory.Exists(Path.Combine(_store.Root, "t1")));
    }

    [Fact]
    public void Ads_runtimes_are_read_only_and_with_noPlc_disabled_by_span_edits()
    {
        Assert.Equal(AdsConfig.Replace("\"ENABLED\": true", "\"ENABLED\": false").Replace("\"READ_ONLY\": false", "\"READ_ONLY\": true")
                .Replace("\"NETID\": \"192.168.0.11.1.1\"", "\"NETID\": \"192.168.0.11.1.1\",\r\n            \"READ_ONLY\": true,\r\n            \"ENABLED\": false"),
            HmiScratchCopier.SetAdsRuntimeFlags(AdsConfig, noPlc: true, out var runtimes));
        Assert.Equal(2, runtimes);
        var readOnly = HmiScratchCopier.SetAdsRuntimeFlags(AdsConfig, noPlc: false, out _);
        Assert.Contains("\"ENABLED\": true", readOnly);
        Assert.DoesNotContain("\"READ_ONLY\": false", readOnly);

        var manifest = Copy("t2");
        var copied = File.ReadAllText(Path.Combine(manifest.ProjectDirectory, "Server", "ADS", "ADS.Config.default.json"));
        Assert.DoesNotContain("\"ENABLED\": true", copied);
        Assert.Equal(AdsConfig, File.ReadAllText(Path.Combine(_project, "Server", "ADS", "ADS.Config.default.json")));
    }

    [Fact]
    public void A_copy_needs_the_restored_server_package_and_a_free_id()
    {
        Copy("t3");
        Assert.Throws<InvalidOperationException>(() => Copy("t3"));
        Assert.Throws<ArgumentException>(() => Copy("../escape"));
        Directory.Delete(Path.Combine(_root, "repo", "Packages", "Beckhoff.TwinCAT.HMI.Server.Engineering.22.0.1"), recursive: true);
        Assert.Contains("restore", Assert.Throws<InvalidOperationException>(() => Copy("t4")).Message);
        Assert.Throws<InvalidOperationException>(() => HmiScratchCopier.Copy(_store, "t5", _store.Load("t3")!.HmiprojPath, true, out _));
    }

    [Fact]
    public void The_diff_and_the_apply_plan_follow_the_baseline_and_refuse_changed_originals()
    {
        var manifest = Copy("t6");
        var copy = manifest.ProjectDirectory;
        File.WriteAllText(Path.Combine(copy, "Pages", "Motors.content"), "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">changed</div>");
        Directory.CreateDirectory(Path.Combine(copy, "Controls"));
        File.WriteAllText(Path.Combine(copy, "Controls", "Gauge.usercontrol"), "<div id=\"Gauge\"></div>");
        File.WriteAllText(Path.Combine(copy, "Controls", "Gauge.usercontrol.json"), "{}");
        File.WriteAllText(Path.Combine(copy, "Images.png"), "png");
        File.Delete(Path.Combine(copy, "Desktop.view"));
        File.WriteAllText(Path.Combine(copy, "Server", "ADS", "ADS.Config.default.json"), "{}");
        File.WriteAllText(Path.Combine(copy, HmiPreviewPageGenerator.FileName("Desktop.view", HmiPreviewLook.Runtime)), "generated");
        File.WriteAllText(Path.Combine(copy, "Properties", "tchmiconfig.json"), "{\r\n  \"startupView\": \"Desktop.view\",\r\n  \"loginPage\": \"Login.html\",\r\n  \"activeTheme\": \"Base\",\r\n  \"content\": []\r\n}");

        var changes = HmiScratchDiff.Compute(manifest);
        Assert.Equal(["Controls/Gauge.usercontrol", "Controls/Gauge.usercontrol.json", "Desktop.view", "Images.png", "Pages/Motors.content", "Properties/tchmiconfig.json"],
            changes.Select(c => c.Url).ToArray());
        Assert.All(changes, c => Assert.False(c.OriginalChanged));

        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Empty(plan.Conflicts);
        Assert.Equal(["create Controls/Gauge.usercontrol", "write Pages/Motors.content", "config Properties/tchmiconfig.json"], plan.Actions.Select(a => $"{a.Kind} {a.Path}").ToArray());
        Assert.Equal(["Controls/Gauge.usercontrol.json"], plan.Actions[0].Dependents);
        Assert.Equal("usercontrol", plan.Actions[0].ItemKind);
        Assert.Equal(manifest.Baseline["Pages/Motors.content"], plan.Actions[1].ExpectedHash);
        Assert.Equal("Login.html", plan.Actions[2].Settings!["loginPage"]);
        Assert.Contains(plan.Skipped, s => s.StartsWith("Desktop.view", StringComparison.Ordinal));
        Assert.Contains(plan.Skipped, s => s.StartsWith("Images.png", StringComparison.Ordinal));

        var onlyPage = HmiScratchApplyPlan.Build(manifest, ["Controls/Gauge.usercontrol"]);
        Assert.Equal(["create Controls/Gauge.usercontrol"], onlyPage.Actions.Select(a => $"{a.Kind} {a.Path}").ToArray());

        // Someone edits the original meanwhile: that file is a conflict.
        File.WriteAllText(Path.Combine(_project, "Pages", "Motors.content"), "edited by someone else");
        File.WriteAllText(Path.Combine(_project, "Controls.txt"), "x");
        var conflicted = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Contains(conflicted.Conflicts, c => c.StartsWith("Pages/Motors.content", StringComparison.Ordinal));
        Assert.DoesNotContain(conflicted.Actions, a => a.Path == "Pages/Motors.content");
    }

    [Fact]
    public void The_server_command_is_the_IDE_template_on_loopback_and_never_the_IDE_ports()
    {
        var command = HmiScratchServerCommands.Build(@"C:\s\Packages\Srv.22.0.1", @"C:\s\HMI", @"C:\s\.engineering_servers\HMI", 61000, 61001);
        var native = HmiScratchServerCommands.NativeFolder(@"C:\s\Packages\Srv.22.0.1");
        Assert.Equal(Path.Combine(native, "TcHmiSrv.exe"), command.Executable);
        Assert.Equal($"--endpoint=\"http://127.0.0.1:61000\" --forceAuthEndpoint=\"http://127.0.0.1:61001\"  --requireAuth=1 --silent=true --creator=true  " +
                     $"--storage=TcHmiTextStorage --storageDir=\"C:\\s\\HMI\" --storageName=Server --extensionDir=\"all={native}\"", command.Arguments);
        Assert.Equal("http://127.0.0.1:61000", command.Endpoint);
        Assert.Throws<ArgumentException>(() => HmiScratchServerCommands.Build("p", "s", "w", 3003, 61001));
        Assert.Throws<ArgumentException>(() => HmiScratchServerCommands.Build("p", "s", "w", 61000, 61000));
        var port = HmiScratchServerCommands.FreePort([]);
        Assert.DoesNotContain(port, HmiScratchServerCommands.ReservedPorts);
    }

    [Fact]
    public void Ids_are_checked_and_new_ones_are_valid()
    {
        Assert.Equal("p6a", HmiScratchStore.ValidateId(" p6a "));
        Assert.Throws<ArgumentException>(() => HmiScratchStore.ValidateId("a/b"));
        Assert.Throws<ArgumentException>(() => HmiScratchStore.ValidateId("-x"));
        var id = HmiScratchStore.NewId();
        Assert.Equal(id, HmiScratchStore.ValidateId(id));
    }

    [Fact]
    public void Changes_already_in_the_original_are_neither_pending_nor_conflicts()
    {
        // After apply_hmi_scratch_changes the original holds the copy's bytes: a second apply has nothing to do and
        // stop_hmi_scratch_server must not keep the copy for "unapplied" work.
        var manifest = Copy("t7");
        var copy = manifest.ProjectDirectory;
        const string page = "<div id=\"Pumps\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"></div>";
        const string motors = "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">changed</div>";
        File.WriteAllText(Path.Combine(copy, "Pages", "Pumps.content"), page);
        File.WriteAllText(Path.Combine(copy, "Pages", "Motors.content"), motors);
        Assert.All(HmiScratchDiff.Compute(manifest), c => Assert.False(c.InOriginal));

        File.WriteAllText(Path.Combine(_project, "Pages", "Pumps.content"), page);
        File.WriteAllText(Path.Combine(_project, "Pages", "Motors.content"), motors);
        var changes = HmiScratchDiff.Compute(manifest);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.True(c.InOriginal));

        var plan = HmiScratchApplyPlan.Build(manifest, null);
        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
        Assert.Equal(["Pages/Motors.content: already in the original.", "Pages/Pumps.content: already in the original."], plan.Skipped.Order().ToArray());

        // A different version in the original is still a conflict.
        File.WriteAllText(Path.Combine(_project, "Pages", "Pumps.content"), "someone else's page");
        Assert.Contains(HmiScratchApplyPlan.Build(manifest, null).Conflicts, c => c.StartsWith("Pages/Pumps.content", StringComparison.Ordinal));
    }

    [Fact]
    public void A_license_refusal_names_the_stopped_server()
    {
        // start_hmi_scratch_server reports which server it started and stopped, as evidence that it ran on loopback.
        var refusal = new HmiScratchLicenseException("460", "http://127.0.0.1:41234", 4321);
        Assert.Equal("http://127.0.0.1:41234", refusal.Endpoint);
        Assert.Equal(4321, refusal.ProcessId);
        Assert.IsAssignableFrom<InvalidOperationException>(refusal);
        Assert.Null(new HmiScratchLicenseException("460").Endpoint);
    }
}
