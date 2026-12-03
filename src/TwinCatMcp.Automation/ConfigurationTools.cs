using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>Engineering-project wrappers. Every mutation is audited and supports a policy-only dry run.</summary>
[McpServerToolType]
public static class ConfigurationTools
{
    [McpServerTool(Name = "list_twincat_projects"), Description("Lists TwinCAT .tsproj projects in the connected solution and the project selected for all system-manager automation tools.")]
    public static async Task<string> ListTwinCatProjects(XaeShellSession session, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(await session.ListTwinCatProjectsAsync(cancellationToken));

    [McpServerTool(Name = "select_twincat_project"), Description("Selects the TwinCAT project used by tree, I/O, mappings, PLC and activation tools. Does not change the ADS runtime target. Audited; dryRun checks policy only.")]
    public static Task<string> SelectTwinCatProject(XaeShellSession session, SafetyGate safety,
        [Description("TwinCAT project name from list_twincat_projects.")] string name, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "SelectTwinCatProject", name, dryRun, () => session.SelectTwinCatProjectAsync(name, cancellationToken));

    [McpServerTool, Description("Creates an empty .sln in a new XAE session. Requires a disconnected session and refuses to overwrite a solution. Then call add_twincat_project. Audited; dryRun checks policy only.")]
    public static Task<string> CreateXaeSolution(XaeShellSession session, SafetyGate safety,
        [Description("Absolute path of the new .sln file.")] string solutionPath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CreateXaeSolution", solutionPath, dryRun, () => session.CreateXaeSolutionAsync(solutionPath, cancellationToken));

    [McpServerTool(Name = "add_twincat_project"), Description("Adds and selects a TwinCAT project in the connected solution using a local TwinCAT .tsproj template. Refuses a nonempty destination directory. Save the project afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddTwinCatProject(XaeShellSession session, SafetyGate safety, string name,
        [Description("Full path to the installed TwinCAT Project.tsproj template.")] string templatePath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddTwinCatProject", name, dryRun, () => session.AddTwinCatProjectAsync(name, templatePath, cancellationToken));

    [McpServerTool, Description("Reads ProduceXml(false) for a tree item in the selected TwinCAT project. Use TIID for I/O, TIRS for real-time CPU settings, TIRT for tasks, TIRR for routes, TIRC for system settings, or an exact tree path. No ConsumeXml commands are issued.")]
    public static async Task<string> GetXaeTreeXml(XaeShellSession session, string treePath, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(new { TreePath = treePath, Xml = await session.GetXaeTreeXmlAsync(treePath, cancellationToken) });

    [McpServerTool, Description("Reads the selected engineering project's target AMS Net ID. This is separate from the MCP ADS connection target.")]
    public static async Task<string> GetXaeTargetNetId(XaeShellSession session, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(new { AmsNetId = await session.GetXaeTargetNetIdAsync(cancellationToken) });

    [McpServerTool, Description("Sets the engineering project's target AMS Net ID without downloading or changing the MCP ADS target. Refused for a Net ID on Safety:BlockedNetIds. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> SetXaeTargetNetId(XaeShellSession session, SafetyGate safety, string amsNetId, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var access = safety.CheckTargetAccess(amsNetId, "SetXaeTargetNetId");
        return Mutate(safety, "SetXaeTargetNetId", amsNetId, dryRun, () => session.SetXaeTargetNetIdAsync(amsNetId, cancellationToken),
            access.IsAllowed ? null : access);
    }

    [McpServerTool, Description("Sets the engineering project's compilation platform: 'TwinCAT OS (ARMV7-A)', 'TwinCAT OS (ARMV7-M)', 'TwinCAT OS (ARMV8-A)', 'TwinCAT OS (x64)', 'TwinCAT OS (x64-E)', 'TwinCAT RT (x64)' or 'TwinCAT RT (x86)'. Does not download. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> SetXaeTargetPlatform(XaeShellSession session, SafetyGate safety, string platform, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "SetXaeTargetPlatform", platform, dryRun, () => session.SetXaeTargetPlatformAsync(platform, cancellationToken));

    [McpServerTool, Description("Creates a configured EtherCAT master under TIID, or a TE1111 simulation device when simulation=true. Does not scan or activate hardware. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> CreateEthercatMaster(XaeShellSession session, SafetyGate safety, string name, bool simulation = false, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CreateEthercatMaster", name, dryRun, () => session.CreateEtherCatMasterAsync(name, simulation, cancellationToken));

    [McpServerTool, Description("Creates an EtherCAT coupler/box/terminal under an existing master or coupler using the installed ESI product catalog. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> CreateEthercatBox(XaeShellSession session, SafetyGate safety, string parentTreePath, string name,
        [Description("ESI product name such as EL1008 or full revision EL1008-0000-0018.")] string productInfo,
        [Description("Optional sibling name to insert before; omitted appends.")] string? before = null, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CreateEthercatBox", parentTreePath + "^" + name, dryRun, () => session.CreateEtherCatBoxAsync(parentTreePath, name, productInfo, before, cancellationToken));

    [McpServerTool, Description("Reads the configured network adapter binding of an Ethernet-based I/O device.")]
    public static async Task<string> GetDeviceAdapter(XaeShellSession session, string treePath, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(await session.GetDeviceAdapterAsync(treePath, cancellationToken));

    [McpServerTool, Description("Sets the project's network adapter binding using DeviceDef/AddressInfo/Pnp; does not activate hardware. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> SetDeviceAdapter(XaeShellSession session, SafetyGate safety, string treePath, string description,
        [Description("NDIS adapter GUID, optionally prefixed with \\DEVICE\\.")] string deviceGuid,
        [Description("12 hexadecimal MAC digits without separators.")] string mac, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "SetDeviceAdapter", treePath, dryRun, () => session.SetDeviceAdapterAsync(treePath, description, deviceGuid, mac, cancellationToken));

    [McpServerTool, Description("Exports an EtherCAT master's ENI configuration to a new absolute file path. Refuses overwriting. Audited; dryRun checks policy only.")]
    public static Task<string> ExportEthercatEni(XaeShellSession session, SafetyGate safety, string treePath, string filePath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "ExportEthercatEni", treePath + " -> " + filePath, dryRun, () => session.TransferEniAsync(treePath, filePath, false, cancellationToken));

    [McpServerTool, Description("Imports an existing ENI configuration file into a TE1111 EtherCAT simulation device in the project. Does not activate hardware. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> ImportEthercatEni(XaeShellSession session, SafetyGate safety, string treePath, string filePath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "ImportEthercatEni", filePath + " -> " + treePath, dryRun, () => session.TransferEniAsync(treePath, filePath, true, cancellationToken));

    [McpServerTool, Description("Reads the selected TwinCAT project's VarLinks XML mapping information.")]
    public static async Task<string> GetMappingInfo(XaeShellSession session, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(new { Xml = await session.GetMappingInfoAsync(cancellationToken) });

    [McpServerTool, Description("Applies VarLinks XML variable mappings to the engineering project. Build the PLC first so process-image symbols exist. XML must have a VarLinks root and no DTD/entities. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> ApplyMappingInfo(XaeShellSession session, SafetyGate safety, string xml, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "ApplyMappingInfo", "VarLinks", dryRun, () => session.ApplyMappingInfoAsync(xml, cancellationToken));

    [McpServerTool, Description("Links two process-image variables by exact tree path in the engineering project. Build the PLC first. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> LinkXaeVariables(XaeShellSession session, SafetyGate safety, string sourceTreePath, string targetTreePath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "LinkXaeVariables", sourceTreePath + " -> " + targetTreePath, dryRun, () => session.LinkVariablesAsync(sourceTreePath, targetTreePath, false, cancellationToken));

    [McpServerTool, Description("Removes a mapping between two process-image variable tree paths in the engineering project. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> UnlinkXaeVariables(XaeShellSession session, SafetyGate safety, string sourceTreePath, string targetTreePath, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "UnlinkXaeVariables", sourceTreePath + " -> " + targetTreePath, dryRun, () => session.LinkVariablesAsync(sourceTreePath, targetTreePath, true, cancellationToken));

    [McpServerTool, Description("Runs TwinCAT.GenerateMappings for the selected TwinCAT project: its I/O > Mappings node is selected in Solution Explorer (the I/O node gets expanded), where XAE offers the command. If XAE does not offer it, that is reported as a failure and nothing is run. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> GenerateXaeMappings(XaeShellSession session, SafetyGate safety, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "GenerateXaeMappings", "selected project", dryRun, () => session.RunMappingCommandAsync(false, cancellationToken));

    [McpServerTool, Description("Runs TwinCAT.CheckVariableLinks for the selected TwinCAT project when XAE offers it. XAE 3.1.4024 and 4026 were not seen to enable this command for any tree item; the tool then fails with a message naming the items it tried and changes nothing (MayHaveApplied false). Use GetMappingInfo to read the links and BuildProject to check them. When it runs it reports command invocation, not a validation verdict. Audited; dryRun checks policy only.")]
    public static Task<string> CheckXaeVariableLinks(XaeShellSession session, SafetyGate safety, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CheckXaeVariableLinks", "selected project", dryRun, () => session.RunMappingCommandAsync(true, cancellationToken), changesProject: false);

    [McpServerTool, Description("Creates a real-time task under TIRT, with or without process image. Does not change the running target. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> CreateRealtimeTask(XaeShellSession session, SafetyGate safety, string name, bool withImage = true, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CreateRealtimeTask", name, dryRun, () => session.CreateRealtimeTaskAsync(name, withImage, cancellationToken));

    [McpServerTool, Description("Adds an input or output process-image variable to a real-time task. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddTaskImageVariable(XaeShellSession session, SafetyGate safety, string taskTreePath, string name, string dataType, bool output = false, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddTaskImageVariable", taskTreePath + "^" + name, dryRun, () => session.AddTaskImageVariableAsync(taskTreePath, name, dataType, output, cancellationToken));

    [McpServerTool, Description("Reads a real-time task's cycle time in microseconds, priority and CPU affinity from the project.")]
    public static async Task<string> GetXaeTaskSettings(XaeShellSession session, string treePath, CancellationToken cancellationToken = default)
        => JsonSerializer.Serialize(await session.GetTaskSettingsAsync(treePath, cancellationToken));

    [McpServerTool, Description("Updates specified real-time task settings in the project: positive cycleTimeUs, priority 1..255, zero-based coreId 0..63. Omitted settings are preserved. Does not change the running target. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> ConfigureXaeTask(XaeShellSession session, SafetyGate safety, string treePath, int? cycleTimeUs = null, int? priority = null, int? coreId = null, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "ConfigureXaeTask", treePath, dryRun, () => session.ConfigureTaskAsync(treePath, cycleTimeUs, priority, coreId, cancellationToken));

    [McpServerTool, Description("Updates project CPU counts and per-core base times. Each core has zero-based CoreId and positive BaseTimeUs. Does not execute SetOnTarget or change running CPU isolation. Read TIRS XML to inspect current settings; save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> ConfigureXaeRealtimeCores(XaeShellSession session, SafetyGate safety, int totalCores, int isolatedCores, CpuCoreConfiguration[] cores, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "ConfigureXaeRealtimeCores", "TIRS", dryRun, () => session.ConfigureRealtimeCoresAsync(totalCores, isolatedCores, cores, cancellationToken));

    [McpServerTool, Description("Adds a PLC project to the selected TwinCAT project using an installed template name. TwinCAT may create its default PlcTask. Save afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddPlcProject(XaeShellSession session, SafetyGate safety, string name, string template = "Standard PLC Template", bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddPlcProject", name, dryRun, () => session.AddPlcProjectAsync(name, template, cancellationToken));

    [McpServerTool, Description("Adds an installed direct library reference to a PLC project. Save and build afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddPlcLibrary(XaeShellSession session, SafetyGate safety, string plcName, string libraryName, string version = "*", string company = "", bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddPlcLibrary", plcName + ":" + libraryName, dryRun, () => session.ChangePlcReferenceAsync(plcName, libraryName, version, company, null, false, cancellationToken));

    [McpServerTool, Description("Adds a PLC library placeholder and its default library resolution. Save and build afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddPlcPlaceholder(XaeShellSession session, SafetyGate safety, string plcName, string placeholderName, string libraryName, string version = "*", string company = "", bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddPlcPlaceholder", plcName + ":" + placeholderName, dryRun, () => session.ChangePlcReferenceAsync(plcName, libraryName, version, company, placeholderName, false, cancellationToken));

    [McpServerTool, Description("Removes a PLC library or placeholder reference by name. Leave version/company empty for name-only removal; if supplied, they must match the reference exactly. Save and build afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> RemovePlcReference(XaeShellSession session, SafetyGate safety, string plcName, string libraryName, string version = "", string company = "", bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "RemovePlcReference", plcName + ":" + libraryName, dryRun, () => session.ChangePlcReferenceAsync(plcName, libraryName, version, company, null, true, cancellationToken));

    [McpServerTool, Description("Imports native .TcPOU/.TcGVL/.TcDUT (and .TcIO, .TcVIS, ...) files into an existing nested PLC project or folder using CreateChild subtype 58; no PLCopen conversion. " +
        "Every file is checked first, also in a dry run: strict UTF-8, a TcPlcObject root whose object element fits the extension, Name equal to the file name, an Id, " +
        "no Name or Id twice in the batch, no object of that name in the target folder, no Id already used in the solution's PLC files (file index), and FBD/LD and CFC bodies " +
        "that pass the format rules of write_plc_object_implementation. If any file fails, nothing is imported; Value.Files lists the problems and warnings per file. " +
        "dryRun=true returns that check with Succeeded=true when the import would be started. After the import the parent is read again and each file is matched " +
        "with the object it produced (Value.Import.Check.Files: tree path, kind, GUID, children, and whether each declaration and body equals the file; graphical " +
        "bodies by fingerprint). XAE can throw and still import some files of a batch (measured); the result names the objects this call created. " +
        "rollbackOnFailure=true deletes them again when the import or the check fails. Succeeded only when every file produced its object. Save and build afterwards. Audited.")]
    public static async Task<string> ImportPlcSourceFiles(XaeShellSession session, SafetyGate safety, PlcProjectIndex index, string parentTreePath, string[] filePaths, bool dryRun = false,
        [Description("Report FBD/LD/CFC bodies that break a format rule as warnings and import them anyway. Default false.")] bool allowGraphicalRuleViolations = false,
        [Description("When the import throws or the post-check fails, delete the objects this call created. Default false.")] bool rollbackOnFailure = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ImportPlcSourceFiles", parentTreePath);
        var (known, notes) = await KnownObjectsAsync(session, index, parentTreePath, cancellationToken);
        var report = NativeImportCheck.Check(filePaths ?? [], known, allowGraphicalRuleViolations);
        var check = new { report.Passed, report.Files, Notes = notes };
        if (dryRun)
            return JsonSerializer.Serialize(new ConfigurationOperationResult(false, decision.IsAllowed && report.Passed, true, decision.Reason, check, report.Error));
        if (!decision.IsAllowed)
            return JsonSerializer.Serialize(new ConfigurationOperationResult(false, false, false, decision.Reason, null, null));
        if (!report.Passed)
            return JsonSerializer.Serialize(new ConfigurationOperationResult(false, false, false, decision.Reason, check, report.Error + ". Nothing was imported."));
        var paths = report.Files.Select(f => f.Path).ToArray();
        var outcome = await session.ImportPlcFilesCheckedAsync(parentTreePath, paths, rollbackOnFailure, decision.Reason, cancellationToken);
        return JsonSerializer.Serialize(new ConfigurationOperationResult(outcome.Applied, outcome.Succeeded, false, decision.Reason,
            new { Imported = paths, Import = outcome, check.Files }, outcome.Error, MayHaveApplied: !outcome.Succeeded && outcome.Applied));
    }

    /// <summary>
    /// The objects an import could collide with: the children of the target folder in XAE (a name there is a certain
    /// conflict) and the objects of the file index (names are reported, Ids refused). Either source may be unavailable.
    /// </summary>
    private static async Task<(IReadOnlyCollection<KnownPlcObject> Known, IReadOnlyList<string> Notes)> KnownObjectsAsync(
        XaeShellSession session, PlcProjectIndex index, string parentTreePath, CancellationToken cancellationToken)
    {
        var known = new List<KnownPlcObject>();
        var notes = new List<string>();
        try
        {
            var parent = await session.GetProjectTreeAsync(parentTreePath, 1, cancellationToken);
            if (parent is null)
                notes.Add($"The target folder '{parentTreePath}' could not be listed in XAE; names were not compared with it.");
            else
                known.AddRange(parent.Children.Select(c => new KnownPlcObject(c.Name, null, $"'{c.TreePath}'", SameFolder: true)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"The target folder '{parentTreePath}' could not be listed in XAE ({ex.Message}); names were not compared with it.");
        }
        try
        {
            var objects = index.All();
            known.AddRange(objects.Select(o => new KnownPlcObject(o.Name, o.Guid, $"file {o.RelativePath}", SameFolder: false)));
            notes.Add($"Names and Ids were compared with {objects.Count} object(s) of the file index under '{index.ProjectRoot}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            notes.Add($"The file index could not be read ({ex.Message}); Ids were not compared with the project.");
        }
        return (known, notes);
    }

    [McpServerTool, Description("Adds a referenced task and program call under the nested PLC project. The real-time TIRT task must already exist; create_realtime_task with withImage=false first. Save and build afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> AddPlcTask(XaeShellSession session, SafetyGate safety, string plcName, string taskName, string programName, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "AddPlcTask", plcName + ":" + taskName, dryRun, () => session.AddPlcTaskAsync(plcName, taskName, programName, cancellationToken));

    [McpServerTool, Description("Sets PLC boot-project autostart and invokes GenerateBootProject(true). Can write boot files to the selected target; requires AllowDownloads. Build first. Audited; dryRun checks policy only.")]
    public static async Task<string> SetPlcBootProject(XaeShellSession session, SafetyGate safety, string plcName, bool autostart, bool dryRun = false, CancellationToken cancellationToken = default)
        => await Mutate(safety, "SetPlcBootProject", plcName, dryRun, () => session.SetPlcBootProjectAsync(plcName, autostart, cancellationToken),
            await XaeTargetGuard.CheckAsync(session, safety, "SetPlcBootProject", cancellationToken));

    [McpServerTool, Description("Runs CheckAllObjects on the nested PLC project without downloading. Value contains the compiler's boolean verdict; Succeeded only reports completion of the invocation. Read get_build_errors for diagnostics. Audited; dryRun checks policy only.")]
    public static Task<string> CheckPlcObjects(XaeShellSession session, SafetyGate safety, string plcName, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "CheckPlcObjects", plcName, dryRun, () => session.CheckPlcObjectsAsync(plcName, cancellationToken));

    [McpServerTool, Description("Sets a parameter on a PLC library placeholder and verifies it by reading the project XML back. parameterName is the qualified constant name. Save and build afterwards. Audited; dryRun checks policy only.")]
    public static Task<string> SetPlcLibraryParameter(XaeShellSession session, SafetyGate safety, string plcName, string libraryItemName, string parameterName, string value, bool dryRun = false, CancellationToken cancellationToken = default)
        => Mutate(safety, "SetPlcLibraryParameter", plcName + ":" + libraryItemName + ":" + parameterName, dryRun, () => session.SetPlcLibraryParameterAsync(plcName, libraryItemName, parameterName, value, cancellationToken));

    private static async Task<string> Mutate<T>(SafetyGate safety, string operation, string subject, bool dryRun, Func<Task<T>> run, SafetyDecision? denial = null,
        bool changesProject = true)
    {
        var decision = denial ?? safety.CheckAutomationOperation(operation, subject);
        if (!decision.IsAllowed || dryRun)
            return JsonSerializer.Serialize(new ConfigurationOperationResult(false, decision.IsAllowed, dryRun, decision.Reason, null, null));
        try
        {
            var result = await run();
            return JsonSerializer.Serialize(new ConfigurationOperationResult(true, true, false, decision.Reason, result, null));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A multi-step COM operation may already have applied part of the requested change. Not so for a check
            // that changes nothing, nor when the operation failed in a read-only step before its first change.
            return JsonSerializer.Serialize(new ConfigurationOperationResult(false, false, false, decision.Reason, null, ex.Message,
                MayHaveApplied: changesProject && ex is not NothingAppliedException));
        }
    }
}
