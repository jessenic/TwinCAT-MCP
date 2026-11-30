using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Safety;

namespace TwinCatMcp.Automation;

/// <summary>
/// MCP tools for driving the TwinCAT XAE Shell (the Visual-Studio-based engineering IDE) through its
/// COM-based Automation Interface — opening/building/cleaning a project, reading build errors, listing and
/// activating hardware configurations, and restarting the runtime.
///
/// Hard requirement: Windows + a local TwinCAT XAE Shell install (see <see cref="XaeShellSession"/> for
/// why this can't be remoted). On any other platform every tool here reports that plainly rather than
/// pretending to work — Source and Runtime tools remain fully available regardless.
///
/// Build/clean/browse/read operations are never gated by the safety toggles, and <c>ActivateConfiguration</c>
/// (the configuration download) / <c>RestartTwinCat</c> are gated by <c>AllowDownloads</c> /
/// <c>AllowRuntimeStateChanges</c> respectively — both can disrupt a running physical system. Every gated
/// operation is recorded to the audit log either way (see <see cref="SafetyGate"/> and <c>SAFETY.md</c>).
/// </summary>
[McpServerToolType]
public static class AutomationTools
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    [McpServerTool, Description("Lists accessible running 32-bit (TcXaeShell.DTE.15.0) and 64-bit (TcXaeShell.DTE.17.0) XAE Shell instances, " +
        "including instanceId, process ID, bitness and open solution path. Does not launch an IDE. Windows only; use the same Windows user and elevation as the IDE.")]
    public static async Task<string> ListXaeShellInstances(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.ListXaeShellInstancesAsync(cancellationToken));

    [McpServerTool, Description("Attaches automation to an already running 32-bit or 64-bit XAE Shell without reopening its solution or changing its UI. " +
        "Choose instanceId from list_xae_shell_instances, or an absolute solutionPath. Omit both only when exactly one instance is accessible. " +
        "Existing automation tools then use this IDE and Source tools follow its solution folder. Disconnect or server shutdown leaves an attached IDE open.")]
    public static async Task<string> AttachXaeShell(
        XaeShellSession session,
        [Description("Exact instanceId (ROT moniker) returned by list_xae_shell_instances. Mutually exclusive with solutionPath.")] string? instanceId = null,
        [Description("Absolute path of the solution already open in the IDE. Mutually exclusive with instanceId.")] string? solutionPath = null,
        CancellationToken cancellationToken = default)
        => Serialize(await session.AttachXaeShellAsync(instanceId, solutionPath, cancellationToken));

    [McpServerTool, Description("Reports the current XAE Shell connection, ownership, attached instance and current solution path without launching an IDE.")]
    public static async Task<string> GetXaeShellConnection(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.GetXaeShellConnectionAsync(cancellationToken));

    [McpServerTool, Description("Disconnects XAE automation. An attached IDE and its solution remain open with pending edits intact. " +
        "An IDE created by this server is quit. Call before switching instances; subsequent open_xae_project can create a new IDE. " +
        "terminate=true ends an IDE this server launched that stopped responding (e.g. open_xae_project timed out): its process is " +
        "killed and unsaved changes in it are lost. Never terminates an attached IDE. Audited.")]
    public static async Task<string> DisconnectXaeShell(XaeShellSession session, SafetyGate safety,
        [Description("Kill the server-launched XAE process instead of quitting it (only when it is stuck).")] bool terminate = false,
        CancellationToken cancellationToken = default)
    {
        if (!terminate)
            return Serialize(await session.DisconnectXaeShellAsync(cancellationToken));
        var decision = safety.CheckAutomationOperation("TerminateXaeShell", "server-launched XAE");
        if (!decision.IsAllowed)
            return Serialize(new { Terminated = false, decision.Reason });
        return Serialize(new { Terminated = true, Detail = await session.TerminateOwnedXaeAsync(cancellationToken), decision.Reason });
    }

    [McpServerTool, Description("Opens a TwinCAT XAE project (.sln or .tsproj) in the XAE Shell, ready for build/automation operations. " +
        "Requires Windows with a local TwinCAT XAE Shell install. " +
        "SLOW OPERATION: the first open cold-launches the XAE Shell, then loads the project — normally ~20–30 s, up to ~60 s on a cold shell. " +
        "This call blocks until the project is fully open; a delay is normal, not a hang. DO NOT RETRY — retries re-enter the same slow path and do not speed things up. " +
        "If XAE shows a dialog while opening, the call returns its text (answer it in XAE). If the open has not finished after Automation:OpenTimeoutSeconds " +
        "(default 300 s) the call returns a timeout error while the open keeps running: check get_project_status; if it never finishes, " +
        "disconnect_xae_shell terminate=true ends an XAE this server launched. " +
        "If the project is already open, this call returns immediately with the current status.")]
    public static async Task<string> OpenXaeProject(
        XaeShellSession session,
        [Description("Full path to the .sln or .tsproj file to open.")] string path,
        CancellationToken cancellationToken = default)
        => Serialize(await session.OpenProjectAsync(path, cancellationToken));

    [McpServerTool, Description("Closes the currently-open XAE project without saving.")]
    public static async Task<string> CloseProject(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.CloseProjectAsync(cancellationToken));

    [McpServerTool, Description("Saves all pending changes in the open XAE project (project files and open documents). " +
        "IMPORTANT after CreatePlcObject/DeletePlcObject/ImportPlcObject: tree changes only persist to the .plcproj/.tsproj on a save " +
        "(Build and ActivateConfiguration save implicitly) — closing without one discards them. Recorded to the audit log.")]
    public static async Task<string> SaveProject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("If true, evaluate the safety decision and report it without saving. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("SaveProject");
        if (!decision.IsAllowed || dryRun)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.SaveAllAsync(decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Reports whether a project is currently open in the XAE Shell, and which one.")]
    public static async Task<string> GetProjectStatus(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.GetProjectStatusAsync(cancellationToken));

    [McpServerTool, Description("Builds the open XAE project (or one of its solution configurations) and reports the resulting error/warning list. " +
        "Not gated by the safety toggles — always permitted, recorded to the audit log. Pass dryRun=true to preview.")]
    public static async Task<string> BuildProject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Solution configuration to build, e.g. 'Release|TwinCAT RT (x64)'. Omit to build the active configuration.")] string? configuration = null,
        [Description("If true, evaluate the safety decision and report it without building. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
        => await GuardedBuildOperation(session, safety, "Build", configuration, dryRun,
            (s, cfg, ct) => s.BuildAsync(cfg, ct), cancellationToken);

    [McpServerTool, Description("Cleans the open XAE project (or one of its solution configurations). " +
        "Not gated by the safety toggles — always permitted, recorded to the audit log. Pass dryRun=true to preview.")]
    public static async Task<string> CleanProject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Solution configuration to clean, e.g. 'Release|TwinCAT RT (x64)'. Omit to clean the active configuration.")] string? configuration = null,
        [Description("If true, evaluate the safety decision and report it without cleaning. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
        => await GuardedBuildOperation(session, safety, "Clean", configuration, dryRun,
            (s, cfg, ct) => s.CleanAsync(cfg, ct), cancellationToken);

    [McpServerTool, Description("Reads the XAE Shell's current error list (from the last build) without triggering a new build.")]
    public static async Task<string> GetBuildErrors(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.GetBuildErrorsAsync(cancellationToken));

    [McpServerTool, Description("Lists the I/O devices configured in the open project's 'I/O Configuration^I/O Devices' ('TIID') tree node, with their enabled/disabled state.")]
    public static async Task<string> ListIoDevices(XaeShellSession session, CancellationToken cancellationToken = default)
        => Serialize(await session.ListIoDevicesAsync(cancellationToken));

    [McpServerTool, Description("Activates the open project's current configuration (the IDE's 'Activate Configuration' / 'Save to Registry' command) — this downloads it to the " +
        "target and can briefly interrupt a running system. There is no concept of multiple named configurations to choose between; this always activates the project as it " +
        "currently stands. Reported as failed if the implicit build the activation runs produces errors, or if the target's 7-day trial license needs a manual renewal " +
        "(Beckhoff license dialog / captcha) — check the result's Error/Detail for which. High-impact: gated by the safety toggles (Safety:AllowDownloads — enable it with " +
        "set_safety_toggles). Pass dryRun=true to preview the decision.")]
    public static async Task<string> ActivateConfiguration(
        XaeShellSession session,
        SafetyGate safety,
        [Description("If true, evaluate the safety decision and report it without activating anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = await XaeTargetGuard.CheckAsync(session, safety, "ActivateConfiguration", cancellationToken)
            ?? safety.CheckAutomationOperation("ActivateConfiguration");
        if (!decision.IsAllowed || dryRun)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ActivateConfigurationAsync(decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Performs a full cold restart of the TwinCAT runtime on the target. " +
        "Highest-impact automation operation: it interrupts whatever the runtime is currently doing. Gated by the safety toggles " +
        "(Safety:AllowRuntimeStateChanges — enable it with set_safety_toggles).")]
    public static async Task<string> RestartTwinCat(
        XaeShellSession session,
        SafetyGate safety,
        [Description("If true, evaluate the safety decision and report it without restarting anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = await XaeTargetGuard.CheckAsync(session, safety, "RestartTwinCat", cancellationToken)
            ?? safety.CheckAutomationOperation("RestartTwinCat");
        if (!decision.IsAllowed || dryRun)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.RestartTwinCatAsync(decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Browses the open project's PLC object tree (folders, POUs, GVLs, DUTs) starting from a tree path " +
        "(e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs', as reported by a previous browse) or the PLC configuration root if omitted. " +
        "Returns a nested structure up to maxDepth levels; every node carries the exact caret-delimited TreePath the mutation tools " +
        "(CreatePlcObject/DeletePlcObject/ReadPlcObjectCode/WritePlcObject*) accept — browse first, then copy paths from the result. " +
        "The nested IEC project node ('TIPC^<PlcProject>^<PlcProject> Project'), where POUs/GVLs/DUTs live and where CreatePlcObject " +
        "parents belong, is included in the walk even though the shell doesn't enumerate it as a child (visible from the root at maxDepth>=2; " +
        "the default maxDepth=3 also shows its top-level folders/objects).")]
    public static async Task<string> GetProjectTree(
        XaeShellSession session,
        [Description("Tree path to start from. Omit to start from the PLC configuration root ('TIPC').")] string? treePath = null,
        [Description("How many levels of children to include below the starting node. Default 3.")] int maxDepth = 3,
        CancellationToken cancellationToken = default)
        => Serialize(await session.GetProjectTreeAsync(treePath, maxDepth, cancellationToken));

    [McpServerTool, Description("Creates a PLC object INSIDE the open project's tree via the Automation Interface — the only " +
        "way to create PLC objects: a single call both writes the file and registers it with the IDE (correct GUID/.xti sync), immediately " +
        "visible to the IDE and build, no manual 'Add Existing Item' needed. Kinds and their parent: " +
        "Folder, Program, Function, FunctionBlock, Interface, Struct, Enum, Union, Alias, Gvl, ParameterList under the project node or a folder; " +
        "Action, Method, Property (and Transition for SFC) under a program or function block; Method and Property under an interface " +
        "(created as interface members); PropertyGet/PropertySet under a property. A Property gets its Get and Set by default (see accessors); " +
        "their paths are returned in Children. Code is ST; fill in declarations and bodies afterwards with WritePlcObjectDeclaration/" +
        "WritePlcObjectImplementation on the returned TreePath (methods, actions and property Get/Set have their own tree paths). " +
        "Save with SaveProject. Not gated by the safety toggles — always permitted, recorded to the audit log. Pass dryRun=true to preview without creating anything.")]
    public static async Task<string> CreatePlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the parent, e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs' for a POU, or '...^POUs^FB_Motor' for a method of FB_Motor.")] string parentTreePath,
        [Description("The new object's name (a valid IEC 61131-3 identifier).")] string name,
        [Description("Object kind: Folder, Program, Function, FunctionBlock, Interface, Struct, Enum, Union, Alias, Gvl, ParameterList, Action, Method, Property, PropertyGet, PropertySet or Transition. 'Pou' with pouType and 'Dut' (a struct) still work.")] string kind,
        [Description("For kind='Pou' only: 'Program', 'Function', or 'FunctionBlock'. Defaults to 'Program'.")] string? pouType = null,
        [Description("Function or method return type, or property / interface property data type (e.g. 'BOOL', 'LREAL', 'ST_Data'). Required for a property; a function defaults to BOOL; omit for a method with no return value.")] string? returnType = null,
        [Description("Method, property or PropertyGet/PropertySet: PUBLIC, PRIVATE, PROTECTED or INTERNAL. Methods and properties default to PUBLIC.")] string? accessModifier = null,
        [Description("Program, function block or interface to extend (EXTENDS).")] string? extends = null,
        [Description("Program or function block: interface(s) to implement (IMPLEMENTS), comma-separated.")] string? implements = null,
        [Description("Alias only: the aliased type, e.g. 'INT' or 'STRING(80)'.")] string? baseType = null,
        [Description("Struct, Enum, Union, Alias, Gvl or ParameterList only: the complete declaration text (e.g. 'TYPE E_Mode :\\r\\n(\\r\\n\\teIdle,\\r\\n\\teRun\\r\\n);\\r\\nEND_TYPE\\r\\n'). Omit for TwinCAT's empty template.")] string? declaration = null,
        [Description("Property only: which accessors to create — GetSet (default), Get, Set or None.")] string? accessors = null,
        [Description("Implementation language of a program, function, function block, method, action, property accessor or transition: ST (default), FBD, LD, SFC (programs/FBs), CFC or IL. Graphical bodies are edited with read/write_plc_object_implementation (see their descriptions) or PLCopen XML import.")] string? language = null,
        [Description("If true, validate that parentTreePath resolves (read-only LookupTreeItem) and report the safety decision, without creating anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("CreatePlcObject");
        if (dryRun)
        {
            // Read-only probe: a dry run should answer "would this parent path work?", not just echo
            // the safety verdict — path discovery is the hard part of using this tool.
            var parent = await session.ValidateTreePathAsync(parentTreePath, cancellationToken);
            return Serialize(new PlcObjectCreationResult(Applied: false, Succeeded: parent.Exists, parent.TreePath, Guid: null, decision.Reason,
                Error: parent.Exists ? null : $"Parent tree path did not resolve: {parent.Error} Browse with GetProjectTree to find a valid path."));
        }

        if (!decision.IsAllowed)
            return Serialize(new PlcObjectCreationResult(Applied: false, Succeeded: false, TreePath: null, Guid: null, decision.Reason, Error: null));

        var options = new PlcObjectCreateOptions(pouType, returnType, accessModifier, extends, implements, baseType, declaration, accessors, language);
        return Serialize(await session.CreatePlcObjectAsync(parentTreePath, name, kind, options, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Reads the declaration and implementation (ST) source of a PLC object (POU/GVL/DUT, or a method/property/action " +
        "child item) from the open XAE session — the IDE's live in-memory text, which is the source of truth while a project is open. " +
        "PREFER this over the file-based ReadPouSource whenever an XAE session has the project open: on-disk .TcPOU files can be stale " +
        "until the IDE saves. Implementation is null for GVLs/DUTs (declaration-only). For FBD, LD, SFC and CFC bodies ImplementationLanguage " +
        "names the language and ImplementationView renders the logic as ST-like text (networks as statements, S=/R= for set/reset coils, " +
        "CFC as calls, SFC as steps/transitions); the stored XML is returned in Implementation only with includeGraphicalXml=true, which is " +
        "what WritePlcObjectImplementation needs to edit a diagram.")]
    public static async Task<string> ReadPlcObjectCode(
        XaeShellSession session,
        [Description("Tree path of the object, as reported by GetProjectTree, e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs^FB_Sample'.")] string treePath,
        [Description("For a graphical (FBD/LD/SFC/CFC) body, also return its XML in Implementation (needed to edit it). Default false.")] bool includeGraphicalXml = false,
        CancellationToken cancellationToken = default)
    {
        var result = await session.ReadPlcObjectCodeAsync(treePath, cancellationToken);
        return Serialize(result.ImplementationView is not null && !includeGraphicalXml ? result with { Implementation = null } : result);
    }

    [McpServerTool, Description("Replaces the declaration block (e.g. 'FUNCTION_BLOCK ...' header plus VAR sections) of a PLC object through " +
        "the open XAE session's Automation Interface — the change lands in the IDE's in-memory project, exactly as if typed in the editor. " +
        "PREFER this over the file-based WritePouDeclaration whenever an XAE session has the project open: direct file edits are invisible " +
        "to the IDE and get overwritten on its next save. Write the COMPLETE block including the header line, matching what ReadPlcObjectCode " +
        "returns. REMEMBER: call SaveProject afterwards to persist to disk, and BuildProject to validate. Pass dryRun=true to preview the " +
        "change without writing anything. Not gated by the safety toggles — always permitted, recorded to the audit log.")]
    public static async Task<string> WritePlcObjectDeclaration(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object, as reported by GetProjectTree.")] string treePath,
        [Description("The complete new declaration text, replacing the existing block verbatim.")] string newDeclarationText,
        [Description("If true, validate the tree path and return the current text without writing — read-only. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        // A dry run never mutates (it resolves the path and returns the current text), so it proceeds
        // regardless of the safety verdict — the verdict still rides along in SafetyReason so the
        // caller learns whether the real write would be allowed.
        var decision = safety.CheckAutomationOperation("WritePlcObjectDeclaration");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        return Serialize(await session.WritePlcObjectCodeAsync(treePath, implementation: false, newDeclarationText, dryRun, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Replaces the implementation body (the executable code) of a POU, method, action or property accessor through the open XAE session's Automation " +
        "Interface — the change lands in the IDE's in-memory project, exactly as if typed in the editor. GVLs and DUTs have no implementation " +
        "and will be rejected. PREFER this over the file-based WritePouImplementation whenever an XAE session has the project open: direct " +
        "file edits are invisible to the IDE and get overwritten on its next save. REMEMBER: call SaveProject afterwards to persist to disk, " +
        "and BuildProject to validate. Pass dryRun=true to preview the change without writing anything. " +
        "Graphical bodies (FBD/LD/SFC/CFC): write the edited XML from ReadPlcObjectCode(includeGraphicalXml=true) — same storage format only " +
        "(FBD and LD share NWL; DefaultViewMode picks the editor view). ST text never replaces a diagram; malformed XML is refused. " +
        "To create graphical logic from scratch, PLCopen XML via ImportPlcObject is an alternative (it lands at the path recorded in the file). " +
        "Not gated by the safety toggles — always permitted, recorded to the audit log.")]
    public static async Task<string> WritePlcObjectImplementation(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the POU, as reported by GetProjectTree.")] string treePath,
        [Description("The complete new implementation source text, replacing the existing body verbatim.")] string newImplementationText,
        [Description("If true, validate the tree path and return the current text without writing — read-only. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        // Same read-only dry-run contract as WritePlcObjectDeclaration.
        var decision = safety.CheckAutomationOperation("WritePlcObjectImplementation");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        return Serialize(await session.WritePlcObjectCodeAsync(treePath, implementation: true, newImplementationText, dryRun, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Deletes a PLC object (POU/GVL/DUT/folder, with all its children) from the open project's tree. " +
        "Irreversible from the agent's perspective. Not gated by the safety toggles — always permitted, recorded to the audit log. " +
        "Pass dryRun=true to preview the decision.")]
    public static async Task<string> DeletePlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object to delete, as reported by GetProjectTree, e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs^OldPou'.")] string treePath,
        [Description("If true, validate that treePath resolves (read-only LookupTreeItem) and report the safety decision, without deleting anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("DeletePlcObject");
        if (dryRun)
        {
            var target = await session.ValidateTreePathAsync(treePath, cancellationToken);
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: target.Exists,
                Error: target.Exists ? null : $"Tree path did not resolve: {target.Error}",
                decision.Reason,
                Detail: target.Exists ? $"Would delete '{target.TreePath}' ({target.Kind})." : null));
        }

        if (!decision.IsAllowed)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.DeletePlcObjectAsync(treePath, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Imports a previously-exported PLCopen XML file into the PLC project — the supported way " +
        "to bring an object in from another project with correct registration. Imported objects land at the paths recorded " +
        "in the file (relative to the PLC project root), not under the given parent. Not gated by the safety toggles — recorded to the audit log.")]
    public static async Task<string> ImportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path identifying the target PLC project (any path inside it works), e.g. 'TIPC^MyPlcProject^MyPlcProject Project'.")] string parentTreePath,
        [Description("Full path to the PLCopen XML file to import (from a previous ExportPlcObject).")] string exportFilePath,
        [Description("If true, evaluate the safety decision and report it without importing anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ImportPlcObject");
        if (!decision.IsAllowed || dryRun)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ImportPlcObjectAsync(parentTreePath, exportFilePath, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Exports a PLC object (POU/GVL/DUT/folder) from the project tree to a PLCopen XML file on disk — the supported " +
        "way to move an object to another project. Not gated by the safety toggles — recorded to the audit log (it writes to disk, like a source edit).")]
    public static async Task<string> ExportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object to export, as reported by GetProjectTree.")] string treePath,
        [Description("Full path to write the PLCopen XML export to (conventionally '.xml').")] string exportFilePath,
        [Description("If true, evaluate the safety decision and report it without exporting anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ExportPlcObject");
        if (!decision.IsAllowed || dryRun)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ExportPlcObjectAsync(treePath, exportFilePath, decision.Reason, cancellationToken));
    }

    private static async Task<string> GuardedBuildOperation(
        XaeShellSession session,
        SafetyGate safety,
        string operationName,
        string? configuration,
        bool dryRun,
        Func<XaeShellSession, string?, CancellationToken, Task<BuildResult>> run,
        CancellationToken cancellationToken)
    {
        var decision = safety.CheckAutomationOperation(operationName);
        if (!decision.IsAllowed || dryRun)
            return Serialize(new { Applied = false, decision.Reason, Result = (BuildResult?)null });

        var result = await run(session, configuration, cancellationToken);
        return Serialize(new { Applied = true, decision.Reason, Result = result });
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
}
