using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The Phase 4 and 5 tools in Files mode (ideMode:'files'), on a project no IDE has open: create_hmi_function
/// registers like the IDE, set_hmi_usercontrol_parameters and add_usercontrol are plain disk writes, delete_hmi_item
/// sends files to the Recycle Bin (replaced here by a recorder) and removes registry entries in one transaction,
/// rename_hmi_item moves files and renames registry entries and references.
/// </summary>
[Collection(HmiFilesLifecycleCollection.Name)]
public sealed class HmiFilesLifecycleToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Automation.Tests", "HmiFilesLifecycle", Guid.NewGuid().ToString("N"));
    private readonly List<string> _recycled = [];
    private string Hmi => Path.Combine(_root, "HMI");
    private string Project => Path.Combine(Hmi, "HMI.hmiproj");
    private string Trash => Path.Combine(_root, "trash");

    private static string Crlf(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static readonly string Hmiproj = Crlf("""
        <?xml version="1.0" encoding="utf-8"?>
        <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <ItemGroup>
            <Folder Include="Pages" />
            <Content Include="Controls\Motor.usercontrol">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Controls\Motor.usercontrol.json">
              <SubType>Content</SubType>
              <DependentUpon>Controls\Motor.usercontrol</DependentUpon>
            </Content>
            <Content Include="Desktop.view">
              <SubType>Content</SubType>
            </Content>
            <Content Include="Pages\Motors.content">
              <SubType>Content</SubType>
            </Content>
          </ItemGroup>
        </Project>
        """);

    private static readonly string Config = Crlf("""
        {
          "startupView": "Desktop.view",
          "loginPage": "",
          "activeTheme": "Base",
          "dependencyFiles": [],
          "userControls": [
            {
              "url": "Controls/Motor.usercontrol"
            }
          ],
          "controls": [],
          "content": [
            {
              "url": "Pages/Motors.content",
              "preload": false,
              "keepAlive": false,
              "loadSync": false,
              "preloadBindings": false
            }
          ],
          "views": [
            {
              "url": "Desktop.view",
              "preload": false,
              "keepAlive": false,
              "preloadBindings": false
            }
          ],
          "userFunctions": []
        }
        """);

    public HmiFilesLifecycleToolTests()
    {
        Directory.CreateDirectory(Path.Combine(Hmi, "Properties"));
        Directory.CreateDirectory(Path.Combine(Hmi, "Pages"));
        Directory.CreateDirectory(Path.Combine(Hmi, "Controls"));
        File.WriteAllText(Path.Combine(_root, "Demo.sln"), "");
        // A restored Framework package as far as the tools look: its runtime folder with permissive schemas.
        var schema = Path.Combine(_root, "Packages", "Beckhoff.TwinCAT.HMI.Framework.14.4.5", "runtimes", "native1.12-tchmi", "Schema");
        Directory.CreateDirectory(schema);
        File.WriteAllText(Path.Combine(schema, "FunctionDescription.Schema.json"), "{}");
        File.WriteAllText(Path.Combine(schema, "UserControlConfig.Schema.json"), "{}");
        File.WriteAllText(Project, Hmiproj);
        File.WriteAllText(Path.Combine(Hmi, "packages.config"), "<packages>\r\n  <package id=\"Beckhoff.TwinCAT.HMI.Framework\" version=\"14.4.5\" />\r\n</packages>");
        File.WriteAllText(Path.Combine(Hmi, "Properties", "tchmiconfig.json"), Config);
        File.WriteAllText(Path.Combine(Hmi, "tsconfig.json"), "{\n  \"compilerOptions\": {\n    \"module\": \"none\"\n  },\n  \"files\": []\n}");
        File.WriteAllText(Path.Combine(Hmi, "Desktop.view"), Crlf("""
            <div id="Desktop" data-tchmi-type="TcHmi.Controls.System.TcHmiView" data-tchmi-width="1024" data-tchmi-height="768">
            <div id="Region1" data-tchmi-type="TcHmi.Controls.System.TcHmiRegion" data-tchmi-left="0" data-tchmi-top="0" data-tchmi-width="400" data-tchmi-height="300" data-tchmi-target-content="Pages/Motors.content">
            </div>
            </div>
            """));
        File.WriteAllText(Path.Combine(Hmi, "Pages", "Motors.content"),
            "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\" data-tchmi-width=\"800\" data-tchmi-height=\"600\">\r\n\r\n</div>");
        File.WriteAllText(Path.Combine(Hmi, "Controls", "Motor.usercontrol"),
            "<div id=\"Motor\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\" data-tchmi-width=\"200\" data-tchmi-height=\"100\">\r\n\r\n</div>");
        File.WriteAllText(Path.Combine(Hmi, "Controls", "Motor.usercontrol.json"), "{\r\n  \"parameters\": []\r\n}");

        Environment.SetEnvironmentVariable("TWINCAT_MCP_HMI_TRASH", Trash);
        // Never the user's Recycle Bin: record the paths and delete them.
        HmiLifecycleTools.FilesRecycle = paths =>
        {
            lock (_recycled)
                _recycled.AddRange(paths.Select(p => Path.GetRelativePath(Hmi, p).Replace('\\', '/')));
            foreach (var path in paths)
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else
                    File.Delete(path);
            }
            return null;
        };
    }

    public void Dispose()
    {
        HmiLifecycleTools.FilesRecycle = TwinCatMcp.Hmi.Files.HmiRecycleBin.Send;
        Environment.SetEnvironmentVariable("TWINCAT_MCP_HMI_TRASH", null);
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private SafetyGate Safety()
        => new(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_root, "audit.log"), NullLogger<OperationAuditLog>.Instance));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement[] Json(string array) => [.. JsonDocument.Parse(array).RootElement.Clone().EnumerateArray()];

    private string Text(string url) => File.ReadAllText(Path.Combine(Hmi, url.Replace('/', '\\')));

    private async Task<T> WithSession<T>(Func<XaeShellSession, PlcProjectIndex, SafetyGate, Task<T>> body)
    {
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        using var index = new PlcProjectIndex(_root);
        return await body(session, index, Safety());
    }

    [Fact]
    public async Task A_function_is_written_and_registered_as_the_IDE_registers_it()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            var arguments = Json("""[{"name":"value","type":"Number"}]""");
            var dry = Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return value.toFixed(1);", arguments: arguments,
                returnType: "String", compile: false, dryRun: true, ideMode: "files", project: Project));
            Assert.True(dry.GetProperty("DryRun").GetBoolean(), dry.ToString());
            Assert.Equal(Hmiproj, File.ReadAllText(Project));
            Assert.False(Directory.Exists(Path.Combine(Hmi, "Functions")));
            Assert.Contains(dry.GetProperty("Files").EnumerateArray(), f => f.GetProperty("Path").GetString() == "Properties/tchmiconfig.json");

            var created = Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return value.toFixed(1);", arguments: arguments,
                returnType: "String", compile: false, ideMode: "files", project: Project));
            Assert.True(created.GetProperty("Applied").GetBoolean(), created.ToString());
            Assert.Equal("Files", created.GetProperty("Mode").GetString());
            Assert.True(File.Exists(Path.Combine(Hmi, "Functions", "FormatSpeed.ts")));
            Assert.True(File.Exists(Path.Combine(Hmi, "Functions", "FormatSpeed.function.json")));
            var registry = created.GetProperty("Registry");
            Assert.Equal("listed", registry.GetProperty("Hmiproj").GetString());
            Assert.Equal("lists Functions/FormatSpeed.js", registry.GetProperty("UserFunctions").GetString());
            Assert.Equal("lists Functions/FormatSpeed.js as JavaScript", registry.GetProperty("DependencyFiles").GetString());
            Assert.Equal("files lists Functions/FormatSpeed.ts", registry.GetProperty("Tsconfig").GetString());
            Assert.Contains("    <Folder Include=\"Functions\\\" />\r\n    <Folder Include=\"Pages\" />", File.ReadAllText(Project));
            Assert.Contains("    <Content Include=\"Functions\\FormatSpeed.function.json\">\r\n      <SubType>Content</SubType>\r\n      <DependentUpon>Functions\\FormatSpeed.ts</DependentUpon>\r\n    </Content>\r\n" +
                            "    <Content Include=\"Functions\\FormatSpeed.ts\">", File.ReadAllText(Project));

            // Never over an existing function; validate sees it registered.
            var again = Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return '';", compile: false, ideMode: "files", project: Project));
            Assert.False(again.GetProperty("Applied").GetBoolean());
            var model = HmiProject.Load(Project);
            Assert.DoesNotContain(model.CheckConsistency(), i => i.Code is "UNREGISTERED_FUNCTION" or "UNREGISTERED_FILE");
            return 0;
        });
    }

    [Fact]
    public async Task User_control_parameters_and_hosts_are_written_without_an_IDE()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            var refused = Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, "Controls/Motor.usercontrol", Json("""[{"name":"Speed","type":"Number"}]"""), project: Project));
            Assert.False(refused.GetProperty("Applied").GetBoolean());
            Assert.Contains("ideMode:'files'", refused.GetProperty("Reason").GetString());

            var parameters = Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, "Controls/Motor.usercontrol",
                Json("""[{"name":"Speed","type":"Number","defaultValue":0}]"""), validate: "warn", ideMode: "files", project: Project));
            Assert.True(parameters.GetProperty("Applied").GetBoolean(), parameters.ToString());
            Assert.Equal("Files", parameters.GetProperty("Mode").GetString());
            Assert.Contains("\"name\": \"data-tchmi-speed\"", Text("Controls/Motor.usercontrol.json"));

            var placed = Parse(await HmiAuthoringTools.EditHmiPage(index, session, safety, new TwinCatMcp.Hmi.Preview.HmiPreviewBrowser(), "Desktop.view",
                Json("""[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol","id":"Motor_1","left":500,"top":0,"parameters":{"Speed":"5"}}]"""),
                validate: "warn", ideMode: "files", project: Project).ContinueWith(t => ((ModelContextProtocol.Protocol.TextContentBlock)t.Result.Content[0]).Text));
            Assert.True(placed.GetProperty("Applied").GetBoolean(), placed.ToString());
            var desktop = Text("Desktop.view");
            Assert.Contains("data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\"", desktop);
            Assert.Contains("data-tchmi-target-user-control=\"Controls/Motor.usercontrol\"", desktop);
            Assert.Contains("data-tchmi-speed=\"5\"", desktop);

            // Removing the parameter with updateHosts takes the host attribute away too.
            var removed = Parse(await HmiScriptTools.SetHmiUserControlParameters(index, session, safety, "Controls/Motor.usercontrol", remove: ["Speed"],
                updateHosts: true, validate: "warn", ideMode: "files", project: Project));
            Assert.True(removed.GetProperty("Applied").GetBoolean(), removed.ToString());
            Assert.DoesNotContain("data-tchmi-speed", Text("Desktop.view"));
            Assert.DoesNotContain("data-tchmi-speed", Text("Controls/Motor.usercontrol.json"));
            return 0;
        });
    }

    [Fact]
    public async Task Delete_recycles_the_files_and_removes_the_registry_entries_in_one_transaction()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            var hmiprojBefore = File.ReadAllText(Project);
            var configBefore = Text("Properties/tchmiconfig.json");
            var tsconfigBefore = Text("tsconfig.json");
            Assert.True(Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return '';", compile: false, ideMode: "files", project: Project))
                .GetProperty("Applied").GetBoolean());
            File.WriteAllText(Path.Combine(Hmi, "Functions", "FormatSpeed.js"), "// compiled");

            var dry = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Functions/FormatSpeed.ts", ideMode: "files", project: Project));
            Assert.True(dry.GetProperty("DryRun").GetBoolean(), dry.ToString());
            Assert.Contains("Recycle Bin", dry.GetProperty("Notes")[0].GetString());
            Assert.True(File.Exists(Path.Combine(Hmi, "Functions", "FormatSpeed.ts")));

            var deleted = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Functions/FormatSpeed.ts", confirm: true, dryRun: false, ideMode: "files", project: Project));
            Assert.True(deleted.GetProperty("Applied").GetBoolean(), deleted.ToString());
            Assert.Equal("not listed", deleted.GetProperty("Registry").GetProperty("Hmiproj").GetString());
            Assert.Equal("not listed", deleted.GetProperty("Registry").GetProperty("Tchmiconfig").GetString());
            Assert.Contains("Functions/FormatSpeed.ts", _recycled);
            Assert.Contains("Functions/FormatSpeed.function.json", _recycled);
            Assert.Contains("Functions/FormatSpeed.js", _recycled);
            var backup = deleted.GetProperty("Registry").GetProperty("Backup").GetString()!;
            Assert.StartsWith(Trash, backup);
            Assert.True(File.Exists(Path.Combine(backup, "files", "Functions", "FormatSpeed.ts")));
            // Only the Folder item the create added stays (the IDE keeps a folder's Folder item too).
            Assert.Equal(hmiprojBefore.Replace("    <Folder Include=\"Pages\" />", "    <Folder Include=\"Functions\\\" />\r\n    <Folder Include=\"Pages\" />"), File.ReadAllText(Project));
            Assert.Equal(configBefore, Text("Properties/tchmiconfig.json"));
            Assert.Equal(tsconfigBefore, Text("tsconfig.json"));

            // The folder itself: its Folder item goes too, and the .hmiproj is back to its bytes.
            var folder = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Functions", confirm: true, dryRun: false, ideMode: "files", project: Project));
            Assert.True(folder.GetProperty("Applied").GetBoolean(), folder.ToString());
            Assert.Equal(hmiprojBefore, File.ReadAllText(Project));
            Assert.False(Directory.Exists(Path.Combine(Hmi, "Functions")));
            return 0;
        });
    }

    [Fact]
    public async Task A_delete_whose_files_cannot_be_recycled_puts_the_registries_back()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            var hmiprojBefore = File.ReadAllText(Project);
            var configBefore = Text("Properties/tchmiconfig.json");
            HmiLifecycleTools.FilesRecycle = _ => "the shell could not move them to the Recycle Bin (code 0x20)";
            var result = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Controls/Motor.usercontrol", confirm: true, dryRun: false, ideMode: "files", project: Project));
            Assert.False(result.GetProperty("Applied").GetBoolean(), result.ToString());
            Assert.Contains("Recycle Bin", result.GetProperty("Reason").GetString());
            Assert.Contains("nothing was deleted", result.GetProperty("Reason").GetString());
            Assert.Equal(hmiprojBefore, File.ReadAllText(Project));
            Assert.Equal(configBefore, Text("Properties/tchmiconfig.json"));
            Assert.True(File.Exists(Path.Combine(Hmi, "Controls", "Motor.usercontrol.json")));
            return 0;
        });
    }

    [Fact]
    public async Task A_folder_delete_the_shell_stops_part_way_keeps_the_registries_in_step_with_the_disk()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            var json = Path.Combine(Hmi, "Controls", "Motor.usercontrol.json");
            // The shell removes one file of the folder, then gives up: the folder is still there, the file is not.
            HmiLifecycleTools.FilesRecycle = _ =>
            {
                File.Delete(json);
                return "the shell aborted moving them to the Recycle Bin";
            };
            var result = Parse(await HmiLifecycleTools.DeleteHmiItem(index, session, safety, "Controls", confirm: true, dryRun: false, ideMode: "files", project: Project));
            Assert.True(Directory.Exists(Path.Combine(Hmi, "Controls")));
            Assert.False(File.Exists(json));
            Assert.False(result.TryGetProperty("Applied", out var applied) && applied.GetBoolean(), result.ToString());
            // Never "nothing was deleted" with the registries put back over a file that is gone.
            Assert.DoesNotContain("nothing was deleted", result.ToString());
            Assert.DoesNotContain("Motor.usercontrol.json", File.ReadAllText(Project));
            return 0;
        });
    }

    [Fact]
    public async Task Compile_without_an_attached_XAE_refuses_to_emit_while_an_IDE_has_the_solution_open()
    {
        if (!OperatingSystem.IsWindows())
            return;
        File.WriteAllText(Path.Combine(Hmi, "Script.ts"), "var x = 1;");
        var original = HmiAuthoringTools.FindIdeHolders;
        // An IDE that has the solution open while its engineering server is not up (loading, restarting, crashed).
        HmiAuthoringTools.FindIdeHolders = (_, _) => [new TwinCatMcp.Hmi.Files.HmiXaeHolder(4242, "TcXaeShell.exe", "window title")];
        try
        {
            await WithSession(async (session, index, safety) =>
            {
                var emit = Parse(await HmiScriptTools.CompileHmiScripts(index, session, safety, project: Project));
                Assert.False(emit.GetProperty("Applied").GetBoolean(), emit.ToString());
                Assert.Contains("4242", emit.GetProperty("Reason").GetString());
                Assert.False(File.Exists(Path.Combine(Hmi, "Script.js")));

                // Type-checking writes nothing and stays allowed.
                var check = Parse(await HmiScriptTools.CompileHmiScripts(index, session, safety, noEmit: true, project: Project));
                Assert.DoesNotContain("4242", check.ToString());
                return 0;
            });
        }
        finally
        {
            HmiAuthoringTools.FindIdeHolders = original;
        }
    }

    [Fact]
    public async Task Rename_and_move_rewrite_files_registries_references_and_the_startup_view()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            // In place: the region on Desktop.view follows.
            var dry = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Pages/Motors.content", "Pages/Drives.content", ideMode: "files", project: Project));
            Assert.True(dry.GetProperty("DryRun").GetBoolean(), dry.ToString());
            Assert.StartsWith("Files mode", dry.GetProperty("Registry").GetProperty("Mechanism").GetString());
            var renamed = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Pages/Motors.content", "Pages/Drives.content", dryRun: false, confirm: true,
                ideMode: "files", project: Project));
            Assert.True(renamed.GetProperty("Applied").GetBoolean(), renamed.ToString());
            Assert.Equal("lists the new path only", renamed.GetProperty("Registry").GetProperty("Hmiproj").GetString());
            Assert.Equal("lists the new path in content", renamed.GetProperty("Registry").GetProperty("Tchmiconfig").GetString());
            Assert.Contains("data-tchmi-target-content=\"Pages/Drives.content\"", Text("Desktop.view"));
            Assert.False(File.Exists(Path.Combine(Hmi, "Pages", "Motors.content")));
            Assert.Empty(_recycled); // an in-place rename moves the file, nothing is removed

            // A move to a new folder: copy, Folder item, original recycled.
            var moved = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Pages/Drives.content", "Machines/Drives.content", dryRun: false, confirm: true,
                ideMode: "files", project: Project));
            Assert.True(moved.GetProperty("Applied").GetBoolean(), moved.ToString());
            Assert.Contains("<Folder Include=\"Machines\\\" />", File.ReadAllText(Project));
            Assert.Contains("Pages/Drives.content", _recycled);
            Assert.Contains("data-tchmi-target-content=\"Machines/Drives.content\"", Text("Desktop.view"));

            // The startup view moves with its view.
            var view = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Desktop.view", "Main.view", dryRun: false, confirm: true, ideMode: "files", project: Project));
            Assert.True(view.GetProperty("Applied").GetBoolean(), view.ToString());
            Assert.Contains("\"startupView\": \"Main.view\"", Text("Properties/tchmiconfig.json"));

            // A user control renamed in place takes its .usercontrol.json along.
            var control = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Controls/Motor.usercontrol", "Controls/Drive.usercontrol", dryRun: false, confirm: true,
                ideMode: "files", project: Project));
            Assert.True(control.GetProperty("Applied").GetBoolean(), control.ToString());
            Assert.True(File.Exists(Path.Combine(Hmi, "Controls", "Drive.usercontrol.json")));
            Assert.Contains("<DependentUpon>Controls\\Drive.usercontrol</DependentUpon>", File.ReadAllText(Project));
            Assert.Contains("\"url\": \"Controls/Drive.usercontrol\"", Text("Properties/tchmiconfig.json"));
            return 0;
        });
    }

    [Fact]
    public async Task A_function_rename_carries_the_new_name_into_its_files_and_registries()
    {
        if (!OperatingSystem.IsWindows())
            return;
        await WithSession(async (session, index, safety) =>
        {
            Assert.True(Parse(await HmiScriptTools.CreateHmiFunction(index, session, safety, "Functions/FormatSpeed", "return '';", compile: false, ideMode: "files", project: Project))
                .GetProperty("Applied").GetBoolean());
            File.WriteAllText(Path.Combine(Hmi, "Functions", "FormatSpeed.js"), "TcHmi.Functions.registerFunctionEx('FormatSpeed', 'TcHmi.Functions.HMI', FormatSpeed);");
            var result = Parse(await HmiLifecycleTools.RenameHmiItem(index, session, safety, "Functions/FormatSpeed.ts", "Functions/FormatRate.ts", dryRun: false, confirm: true,
                ideMode: "files", project: Project));
            Assert.True(result.GetProperty("Applied").GetBoolean(), result.ToString());
            Assert.Contains("FormatRate", Text("Functions/FormatRate.ts"));
            Assert.Contains("\"name\": \"FormatRate\"", Text("Functions/FormatRate.function.json"));
            var config = Text("Properties/tchmiconfig.json");
            Assert.Contains("\"url\": \"Functions/FormatRate.js\"", config);
            Assert.Contains("\"name\": \"Functions/FormatRate.js\"", config);
            Assert.DoesNotContain("FormatSpeed", config);
            Assert.Contains("\"Functions/FormatRate.ts\"", Text("tsconfig.json"));
            Assert.DoesNotContain("FormatSpeed", Text("tsconfig.json"));
            Assert.DoesNotContain("FormatSpeed", File.ReadAllText(Project));
            Assert.Contains("Functions/FormatSpeed.ts", _recycled);
            Assert.True(File.Exists(Path.Combine(Hmi, "Functions", "FormatRate.js")));
            return 0;
        });
    }
}

/// <summary>The Files lifecycle tests replace the process-wide recycler and trash folder, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HmiFilesLifecycleCollection
{
    public const string Name = "HMI Files lifecycle";
}
