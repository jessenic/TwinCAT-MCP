using System.ComponentModel;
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

    [McpServerTool, Description("Closes the currently-open XAE project WITHOUT saving. Refused (Open stays true, Unsaved lists what would be lost) while XAE has " +
        "unsaved documents, holds code written in this session that is not in its file yet, or PLC objects were created, deleted or imported through this server " +
        "since the last save_project: a close drops that without any prompt. Other unsaved project changes (libraries, tasks, I/O, links, edits made by hand in XAE's tree) " +
        "are NOT detected. Run save_project first; pass discardUnsaved=true only to throw the unsaved work away.")]
    public static async Task<string> CloseProject(XaeShellSession session,
        [Description("Close although unsaved work would be lost. Default false.")] bool discardUnsaved = false,
        CancellationToken cancellationToken = default)
        => Serialize(await session.CloseProjectAsync(discardUnsaved, cancellationToken));

    [McpServerTool, Description("Saves all pending changes in the open XAE project (project files and open documents). " +
        "IMPORTANT after CreatePlcObject/DeletePlcObject/ImportPlcObject: tree changes only persist to the .plcproj/.tsproj on a save " +
        "(Build and ActivateConfiguration save implicitly) — closing without one discards them. " +
        "The save is checked, not assumed: every declaration/implementation written in this session is compared with the IDE object and with its file on disk. " +
        "Succeeded is false, with the objects named in Error, when written code is empty now, is the text from before the write again, belongs to an object that " +
        "no longer exists, or did not reach the file; Warnings lists objects whose text changed in another way since the write, objects whose file is unknown " +
        "and documents that are still unsaved. A loss in the IDE is reported by ONE save (the state found then is what later saves compare with), so read Error " +
        "every time; a build before the save does not use it up. Recorded to the audit log.")]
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
        "When the build fails and the Error List is empty (an XAE started by automation keeps it empty), the errors are the compiler lines of the Build pane, with file and line. " +
        "Result.WrittenObjectWarnings lists code written in this session that is empty, changed or missing from its file after the build (a build with 0 errors does not prove the code is there); " +
        "WrittenCodeLost=true marks a loss among them (empty, reverted to the text from before the write, object gone, not in the file): the build then ran WITHOUT the written code, whatever Succeeded says, " +
        "and save_project will fail on the same objects. " +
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

    [McpServerTool, Description("Reads the XAE Shell's current error list (from the last build) without triggering a new build. " +
        "When the Error List is empty (an XAE started by automation keeps it empty), it reads the error lines of the last build or check in the Build pane.")]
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
        "The new object can be written at once: creation saves the object's file, looks the object up again and returns its Id (Guid) and File " +
        "as stored on disk (Guid is null for folders, and with a Warning when the file does not hold the object yet). " +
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
        "NOT for negated inputs, outputs and coils, CFC as statements in execution order, SFC as steps/transitions). " +
        "A value the view does not show is listed in a closing (* NOT RENDERED: ... *) line with its field and network, and NotRenderedCount counts them; " +
        "Edges are R_EDGE(...)/F_EDGE(...), a jump coil is IF ... THEN JMP label; END_IF; and a return coil IF ... THEN RETURN; END_IF; (flag meanings measured on TwinCAT 3.1.4024 and 3.1.4026). " +
        "The stored XML is returned in Implementation only with " +
        "includeGraphicalXml=true, which is what WritePlcObjectImplementation needs to edit a diagram. " +
        "LARGE DIAGRAMS (a small FBD action is 60-200 kB of XML): minifyGraphicalXml=true drops the layout whitespace (about half the size; it writes back " +
        "unchanged); toFile=true writes declaration and implementation to files and returns path, size and SHA-256 instead of the text " +
        "(write back with newImplementationTextFile); listNetworks=true lists an FBD/LD body's networks; network='3' (number, title or label) returns " +
        "only that network's XML and view, to be changed with EditPlcObjectNetwork. " +
        "Every graphical read returns Body: BodyHash (SHA-256 of the canonical form), BodyChars, MinifiedChars, NetworkCount and per network Id, Hash, Chars and Title. " +
        "Every read returns DeclarationHash and ImplementationHash (for ST: SHA-256 of the text with LF line ends and no trailing line breaks; for a graphical body: BodyHash). " +
        "Pass them to the write tools (expectedTextHash, expectedBodyHash, expectedNetworkHash) so a write never overwrites a newer version. " +
        "Whole-body XML above 50,000 characters is not inlined: Implementation is null and Notice points to network=, minifyGraphicalXml or toFile; inlineLargeBody=true returns it anyway. " +
        "The result is JSON with relaxed escaping: < > & ' appear as they are; only quotes, backslashes and control characters are escaped.")]
    public static async Task<string> ReadPlcObjectCode(
        XaeShellSession session,
        [Description("Tree path of the object, as reported by GetProjectTree, e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs^FB_Sample'.")] string treePath,
        [Description("For a graphical (FBD/LD/SFC/CFC) body, also return its XML in Implementation (needed to edit it). Default false.")] bool includeGraphicalXml = false,
        [Description("Return graphical XML without whitespace between elements (values are untouched). Default false.")] bool minifyGraphicalXml = false,
        [Description("FBD/LD only: return just this network (1-based number, or its title or label; '#3' always means position 3) in Implementation and ImplementationView.")] string? network = null,
        [Description("FBD/LD only: also return the list of networks (number, title, label, comment, size). Default false.")] bool listNetworks = false,
        [Description("Write Declaration and Implementation (graphical XML included) to new files instead of returning them; the result has ImplementationFile/DeclarationFile with Path, Bytes and Sha256. Default false.")] bool toFile = false,
        [Description("With toFile: absolute local path of the directory for the files (created if missing; not a TwinCAT/Windows system folder, no network or \\\\?\\ path). Default: %TEMP%\\TwinCatMcp\\plc-code. Existing files are never overwritten.")] string? outputDirectory = null,
        [Description("Return ImplementationView for graphical bodies. Default true; set false to save output when only the XML is needed.")] bool includeView = true,
        [Description("Return whole-body graphical XML inline even when it is longer than the inline limit (50,000 characters). Default false: Notice then says how to read it by network or as a file.")] bool inlineLargeBody = false,
        [Description("Also return the elements with the Ids the edit tools take. FBD/LD: Elements, the assignments, coils, boxes, pins and operands for edit_plc_network_elements " +
            "(of the selected network only, when network= is given). CFC: CfcElements, each element with its Id, kind, execution number, text, position and pins with their connections, " +
            "for edit_cfc_elements. SFC: SfcElements, the steps, transitions, branches, jumps and action associations with Id and place, for edit_sfc_chart. Default false.")] bool listElements = false,
        CancellationToken cancellationToken = default)
    {
        var result = await session.ReadPlcObjectCodeAsync(treePath, cancellationToken);
        if (!result.Succeeded)
            return Serialize(result);
        var shaped = TwinCatMcp.Source.PlcCodeOutput.Shape(treePath.Split('^')[^1], result.Declaration, result.Implementation,
            new TwinCatMcp.Source.CodeReadOptions(includeGraphicalXml, minifyGraphicalXml, network, listNetworks, toFile, outputDirectory, includeView, inlineLargeBody, listElements));
        return Serialize(result with
        {
            Declaration = shaped.Declaration,
            Implementation = shaped.Implementation,
            ImplementationView = shaped.ImplementationView,
            Networks = shaped.Networks,
            Network = shaped.Network,
            ImplementationFile = shaped.ImplementationFile,
            DeclarationFile = shaped.DeclarationFile,
            ImplementationLength = shaped.ImplementationLength,
            NotRenderedCount = shaped.NotRenderedCount,
            Body = shaped.Body,
            Notice = shaped.Notice,
            Elements = shaped.Elements,
            CfcElements = shaped.CfcElements,
            SfcElements = shaped.SfcElements,
        });
    }

    private const string VerifiedWriteNote =
        "VERIFIED: after the write the object's file is saved in XAE, the text is read back from the IDE through a new tree lookup and compared with what was written, " +
        "and the file on disk is checked. Succeeded=true means the read-back matched (Verified, StoredState 'match', StoredLength); otherwise Succeeded=false and " +
        "Error says what the object holds now (empty, the previous text, or different text) — never assume a write landed without Succeeded=true. " +
        "OnDisk tells whether the file holds the text too (null with a Warning when the object's file could not be determined: then nothing was saved or checked on disk). " +
        "Applied=true with StoredState 'unknown' and MayHaveApplied=true means the text was set but could not be read back. " +
        "A newly created object can be written at once. ";

    private const string ProtocolNote =
        "PROTOCOL: pass the hash from the read (expectedTextHash, or expectedBodyHash for a graphical body); if the object changed since, the result is Conflict=true " +
        "with CurrentHash and CurrentView and nothing is written. One writer per solution across server processes. " +
        "Before every write a backup of the object and all its children (actions, methods, properties, accessors, transitions) is read from XAE and saved under " +
        "%LOCALAPPDATA%\\TwinCatMcp\\plc-backup; BackupPath names it and restore_plc_object_backup puts it back. PreviousText is returned only below 4,000 characters. " +
        "Sha256Before and Sha256After are the hashes before and after. A dry run returns Changed, Sha256Before, the would-be Sha256After, Diff (a unified diff of the " +
        "rendered view, per network for FBD/LD, or of the text), Counts and XmlChangedOutsideView (the XML changes but the view does not); it never returns the raw XML. " +
        "Refused while XAE is logged in to the PLC. If XAE shows a dialog, the result is Blocked=true with BlockingDialog (the server never answers it). " +
        "Editors of the file that are open are listed in OpenEditors; on TwinCAT 3.1.4026 a graphical write closes them. " +
        "If the read-back differs from what was written, Diff and StoredDiff show both sides and the backup keeps the text from before; restoreOnMismatch=true writes it back. ";

    private const string GraphicalChecksNote =
        "FBD/LD and CFC bodies are checked against the format's rules on the stored and on the new body; only rules the write newly breaks are refused " +
        "(Error lists them), and the ones the stored body already breaks come back as warnings, so a body TwinCAT wrote with an oddity can still be edited. " +
        "FBD/LD: every element has its type's fields, list typing, TypeList, value forms, unique Ids, demux VarIds, unique labels, a label for every jump, and per box: " +
        "InputFlags at least as long as InputItems, parameter lists, EN/ENO, function block instance. CFC: unique Ids, connections between existing pins, one connection per input, box texts, Bounds. " +
        "In the inserted or changed networks the server repairs list typing, Ids and demux VarIds already used elsewhere, BranchCounter, and TypeList entries; Repairs lists each change. " +
        "A write that removes something is refused unless allowRemoval equals the count: a dropped network, or fewer boxes, operands or box inputs in a network, " +
        "a negation, set, reset, edge, jump or return flag that is gone, or a cleared title, comment or label or a comment cut to less than half " +
        "(CFC: fewer elements or connections). A network that only moved is not a removal. A dry run returns Removals (by network and operand name) and RemovalCount. ";

    private const string EscapingNote =
        "Escaping: pass graphical XML exactly as it was read. In the JSON arguments only quotes, backslashes and control characters are escaped (as JSON requires); " +
        "inside the XML, values keep their XML escapes (&lt; &gt; &amp; &quot;). Do not escape the XML a second time. ";

    [McpServerTool, Description("Replaces the declaration block (e.g. 'FUNCTION_BLOCK ...' header plus VAR sections) of a PLC object through " +
        "the open XAE session's Automation Interface — the change lands in the IDE's project, exactly as if typed in the editor. " +
        "PREFER this over the file-based WritePouDeclaration whenever an XAE session has the project open: direct file edits are invisible " +
        "to the IDE and get overwritten on its next save. Write the COMPLETE block including the header line, matching what ReadPlcObjectCode " +
        "returns. " + VerifiedWriteNote + ProtocolNote +
        "Call SaveProject afterwards (project files; it also re-checks every written object) and BuildProject to validate. Pass dryRun=true to preview the " +
        "change without writing anything. Not gated by the safety toggles — always permitted, recorded to the audit log.")]
    public static async Task<string> WritePlcObjectDeclaration(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object, as reported by GetProjectTree.")] string treePath,
        [Description("The complete new declaration text, replacing the existing block verbatim. Give this or newDeclarationTextFile.")] string? newDeclarationText = null,
        [Description("If true, run the checks and return the diff and hashes (and PreviousText below 4,000 characters) without writing to the project. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .txt, .st or .xml file holding the new declaration, instead of newDeclarationText. Strict UTF-8 (or UTF-16 with BOM): an ANSI/Windows-1252 file is refused. The file is only read; the previous declaration is then returned as a file too (PreviousTextFile).")] string? newDeclarationTextFile = null,
        [Description("DeclarationHash from the read. If the declaration changed since, nothing is written and the result is Conflict=true. Recommended.")] string? expectedTextHash = null,
        [Description("If the read-back differs from what was written, write the text from before back. Default false: both diffs and the backup are reported.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var text = TwinCatMcp.Source.ToolFilePaths.TextOrFile(newDeclarationText, newDeclarationTextFile, nameof(newDeclarationText), nameof(newDeclarationTextFile));
        // A dry run never mutates (it resolves the path and returns the current text), so it proceeds
        // regardless of the safety verdict — the verdict still rides along in SafetyReason so the
        // caller learns whether the real write would be allowed.
        var decision = safety.CheckAutomationOperation("WritePlcObjectDeclaration", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: false, _ => text,
            new PlcCodeWriteOptions(dryRun) { ExpectedHash = expectedTextHash, RestoreOnMismatch = restoreOnMismatch }, decision.Reason, cancellationToken);
        AuditOutcome(safety, "WritePlcObjectDeclaration", treePath, dryRun, result);
        return Serialize(PreviousToFile(result, treePath, "declaration", toFile: newDeclarationTextFile is not null));
    }

    /// <summary>The audit entry for the outcome of a PLC code write: subject = tree path, hashes, backup, dry run or real, verification.</summary>
    internal static void AuditOutcome(SafetyGate safety, string operation, string treePath, bool dryRun, PlcCodeWriteResult result)
        => safety.RecordOutcome(operation, treePath, PlcWriteProtocol.AuditDetails(dryRun, result.Sha256Before, result.Sha256After, result.BackupPath,
            dryRun ? result.Conflict ? "dry run: conflict" : result.Succeeded ? "dry run: accepted" : "dry run: refused" : PlcWriteProtocol.Verification(result)));

    [McpServerTool, Description("Replaces the implementation body (the executable code) of a POU, method, action or property accessor through the open XAE session's Automation " +
        "Interface — the change lands in the IDE's project, exactly as if typed in the editor. GVLs and DUTs have no implementation " +
        "and will be rejected. PREFER this over the file-based WritePouImplementation whenever an XAE session has the project open: direct " +
        "file edits are invisible to the IDE and get overwritten on its next save. " + VerifiedWriteNote + ProtocolNote +
        "Call SaveProject afterwards (project files; it also re-checks every written object) and BuildProject to validate. Pass dryRun=true to preview the change without writing anything. " +
        "Graphical bodies (FBD/LD/SFC/CFC): write the edited XML from ReadPlcObjectCode(includeGraphicalXml=true) — same storage format only " +
        "(FBD and LD share NWL; DefaultViewMode picks the editor view). ST text never replaces a diagram; malformed XML is refused. Minified XML is accepted " +
        "(it is given line breaks before it goes to XAE, which would otherwise alter empty values). For large diagrams pass newImplementationTextFile " +
        "(e.g. the file from ReadPlcObjectCode toFile=true, edited) or change one network with EditPlcObjectNetwork. " + EscapingNote +
        "A graphical write makes XAE reload the whole POU file from disk; the tool saves pending text of that file first, compares every other " +
        "member (actions, methods, properties) before and after, writes back text that reverted and fails if something could not be put back. " +
        GraphicalChecksNote +
        "Write status by language: FBD and LD are checked as above. CFC is checked for Ids, pins, connections, box, composer and selector texts and removals " +
        "(what XAE accepts unchanged is a warning; the execution order is the position in the element list). SFC is checked as a chart (one initial step, " +
        "steps and transitions alternate, jumps name existing steps, action qualifiers and times); a write may add steps, transitions, jumps, branches and " +
        "action associations, remove steps, transitions and action associations (with allowRemoval; counted by Id), and move the element after a step or " +
        "transition into a new branch there (as edit_sfc_chart sfc_add_branch does). Other structural changes (a removed branch or jump, elements that change " +
        "their order, an element moved into another sequence, an embedded action or transition body that changes or goes) are refused: make them in XAE. EditCfcElements and EditSfcChart do these edits by Id. " +
        "If the object's file cannot be determined, a graphical write is refused (the other members of the POU could not be protected). " +
        "The write changes the IDE's project only: run SaveProject to put it on disk. " +
        "PLCopen XML (ImportPlcObject) is the route for new objects and for moving objects between projects, not for editing an existing diagram: " +
        "the import converts the diagram and may change Ids and layout. " +
        "Not gated by the safety toggles — always permitted, recorded to the audit log.")]
    public static async Task<string> WritePlcObjectImplementation(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the POU, as reported by GetProjectTree.")] string treePath,
        [Description("The complete new implementation source text, replacing the existing body verbatim. Give this or newImplementationTextFile.")] string? newImplementationText = null,
        [Description("If true, run all checks and return Changed, the hashes, Diff and Counts (and PreviousText for ST below 4,000 characters; never the graphical XML) without writing to the project. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .st, .txt or .xml file holding the new implementation (ST or graphical XML), instead of newImplementationText. Strict UTF-8 (or UTF-16 with BOM): an ANSI/Windows-1252 file is refused, because its non-ASCII characters would be damaged. No network (\\\\server\\share) or \\\\?\\ paths. The file is only read; the previous body is then returned as a file too (PreviousTextFile).")] string? newImplementationTextFile = null,
        [Description("No longer has an effect: a box with fewer InputFlags entries than inputs is always refused, because the POU then drops out of the compile and the export. Kept so existing calls still work.")] bool allowInputFlagMismatch = false,
        [Description("The number of removals the write may make (FBD/LD: networks, boxes, operands, box inputs; CFC: elements and connections; SFC: steps, transitions, jumps, branches, action associations, embedded bodies). Run with dryRun=true first: RemovalCount and Removals say what would go. Omit when nothing is to be removed.")] int? allowRemoval = null,
        [Description("Graphical body: Body.BodyHash from the read. If the body changed since, nothing is written and the result is Conflict=true. Recommended.")] string? expectedBodyHash = null,
        [Description("ST body: ImplementationHash from the read (the same check as expectedBodyHash).")] string? expectedTextHash = null,
        [Description("If the read-back differs from what was written, write the text from before back. Default false: both diffs and the backup are reported.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var text = TwinCatMcp.Source.ToolFilePaths.TextOrFile(newImplementationText, newImplementationTextFile, nameof(newImplementationText), nameof(newImplementationTextFile));
        var expected = OneExpectedHash(expectedBodyHash, expectedTextHash);
        // Same read-only dry-run contract as WritePlcObjectDeclaration.
        var decision = safety.CheckAutomationOperation("WritePlcObjectImplementation", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, _ => text,
            new PlcCodeWriteOptions(dryRun, allowInputFlagMismatch, allowRemoval) { ExpectedHash = expected, RestoreOnMismatch = restoreOnMismatch },
            decision.Reason, cancellationToken);
        AuditOutcome(safety, "WritePlcObjectImplementation", treePath, dryRun, result);
        return Serialize(PreviousToFile(result, treePath, "implementation", toFile: newImplementationTextFile is not null));
    }

    /// <summary>expectedBodyHash and expectedTextHash are the same check; both may be given only when they agree.</summary>
    internal static string? OneExpectedHash(string? expectedBodyHash, string? expectedTextHash)
    {
        if (!string.IsNullOrWhiteSpace(expectedBodyHash) && !string.IsNullOrWhiteSpace(expectedTextHash) &&
            !string.Equals(expectedBodyHash.Trim(), expectedTextHash.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("expectedBodyHash and expectedTextHash differ; pass the one hash the read returned.");
        return string.IsNullOrWhiteSpace(expectedBodyHash) ? string.IsNullOrWhiteSpace(expectedTextHash) ? null : expectedTextHash : expectedBodyHash;
    }

    [McpServerTool, Description("Changes ONE network of an FBD/LD body without sending the whole diagram: replace or delete a network, or insert a new one. " +
        "Read the network first with ReadPlcObjectCode(network='<number or title>') (or listNetworks=true for the list), edit its XML (one <o> element with a " +
        "NetworkItems list) and pass it back here; the rest of the body is kept as it is. The write goes through the same verified path as " +
        "WritePlcObjectImplementation (read-back comparison, file check, protection of the POU's other members, format rules, removal guard, backup, hashes) and returns the same result fields; " +
        "the body from before the edit is in the backup (BackupPath). " +
        "Name the network by networkId (its Id from Body.Networks) and pass expectedNetworkHash (its Hash from the read): the Id decides, network is then only a hint, and " +
        "a network that changed or is gone is a Conflict with CurrentHash and CurrentView, and nothing is written. expectedBodyHash checks the whole body. " +
        "A dry run returns Diff for the changed networks only, with Counts of networks added, removed and changed. " +
        "A network read with minifyGraphicalXml=true can be passed as it is. " + EscapingNote +
        "The edit changes the IDE's project only: run SaveProject to put it on disk. " +
        "A network copied from another one may keep its Ids: the server gives Ids and demux VarIds that are used elsewhere in the body new values and lists that in Repairs. " +
        "replace refuses a network with fewer boxes, operands, box inputs or flags than before, or with a cleared title, comment or label, unless allowRemoval equals RemovalCount from a dry run; delete removes the named network " +
        "(its content is listed in Warnings) and nothing else. " +
        "Not gated by the safety toggles — always permitted, recorded to the audit log. Pass dryRun=true to run the checks without writing.")]
    public static async Task<string> EditPlcObjectNetwork(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the POU, action, method or accessor with the FBD/LD body.")] string treePath,
        [Description("replace, insert or delete.")] string operation,
        [Description("replace/delete: the network's 1-based number, or its title or label; '#3' always means position 3 (needed when titles are numbers: a number that is also another network's title is refused as ambiguous). insert: the number the new network gets (1 = first); omit or 0 to append.")] string? network = null,
        [Description("replace/insert: the network's XML (one <o> element as returned by ReadPlcObjectCode with network=...). Give this or networkXmlFile.")] string? networkXml = null,
        [Description("replace/insert: absolute local path of a .xml or .txt file (strict UTF-8) holding the network's XML, instead of networkXml. The file is only read.")] string? networkXmlFile = null,
        [Description("No longer has an effect: a box with fewer InputFlags entries than inputs is always refused, because the POU then drops out of the compile and the export. Kept so existing calls still work.")] bool allowInputFlagMismatch = false,
        [Description("If true, run all checks without writing. Default false.")] bool dryRun = false,
        [Description("replace: the number of removals the new network may make (boxes, operands, box inputs), as RemovalCount from a dry run. Omit when nothing is to be removed.")] int? allowRemoval = null,
        [Description("replace/delete: the network's Id (Body.Networks[].Id from the read, e.g. '7' or '7L'). The Id decides which network is changed; network is then only a hint. Recommended.")] string? networkId = null,
        [Description("replace/delete, with networkId: the network's Hash from the read. If the network changed since, nothing is written and the result is Conflict=true.")] string? expectedNetworkHash = null,
        [Description("Body.BodyHash from the read. If the body changed since, nothing is written and the result is Conflict=true.")] string? expectedBodyHash = null,
        [Description("If the read-back differs from what was written, write the body from before back. Default false: both diffs and the backup are reported.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var op = operation?.Trim().ToLowerInvariant();
        if (op is not ("replace" or "insert" or "delete"))
            throw new ArgumentException("operation must be replace, insert or delete.");
        var xml = op == "delete" ? null
            : TwinCatMcp.Source.ToolFilePaths.TextOrFile(networkXml, networkXmlFile, nameof(networkXml), nameof(networkXmlFile));
        if (op == "delete" && (networkXml is not null || networkXmlFile is not null))
            throw new ArgumentException("delete takes no network XML.");
        var byId = !string.IsNullOrWhiteSpace(networkId);
        if (op == "insert" && byId)
            throw new ArgumentException("insert takes no networkId: the new network has none yet. Give network (the number it gets) and expectedBodyHash.");
        if (!byId && !string.IsNullOrWhiteSpace(expectedNetworkHash))
            throw new ArgumentException("expectedNetworkHash needs networkId: the hash belongs to the network with that Id.");
        if (op != "insert" && string.IsNullOrWhiteSpace(network) && !byId)
            throw new ArgumentException($"{op} needs networkId (recommended) or network: the 1-based number, or the network's title or label.");
        var position = 0;
        if (op == "insert" && !string.IsNullOrWhiteSpace(network) && !int.TryParse(network.Trim(), out position))
            throw new ArgumentException("For insert, network is the number the new network gets (1 = first; 0 or omitted = append).");

        var decision = safety.CheckAutomationOperation("EditPlcObjectNetwork",
            $"{treePath}: {op} network {(byId ? $"Id {networkId}" : network ?? "(append)")}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        int? affected = null;
        int? byIdIndex = null;
        var hints = new List<string>();
        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, body =>
        {
            if (!TwinCatMcp.Source.NwlNetworks.IsNwl(body))
                throw new ArgumentException($"'{treePath}' has no FBD/LD body (it is {XaeShellSession.GraphicalLanguage(body) ?? "ST"}); networks can only be edited in FBD/LD.");
            // The Id decides; a position or title the caller also gave is a hint, and a different answer is reported.
            var selector = network;
            if (byIdIndex is { } at)
            {
                if (!string.IsNullOrWhiteSpace(network))
                {
                    int? hinted = null;
                    try { hinted = TwinCatMcp.Source.NwlNetworks.ResolveIndex(body, network); }
                    catch (ArgumentException) { }
                    if (hinted != at)
                        hints.Add($"network '{network}' was a hint; the network with Id {networkId} is number {at} now, and that one was changed.");
                }
                selector = $"#{at}";
            }
            switch (op)
            {
                case "replace":
                    affected = TwinCatMcp.Source.NwlNetworks.ResolveIndex(body, selector!);
                    return TwinCatMcp.Source.NwlNetworks.Replace(body, selector!, xml!);
                case "delete":
                    affected = TwinCatMcp.Source.NwlNetworks.ResolveIndex(body, selector!);
                    return TwinCatMcp.Source.NwlNetworks.Delete(body, selector!);
                default:
                    var updated = TwinCatMcp.Source.NwlNetworks.Insert(body, position, xml!);
                    affected = position == 0 ? TwinCatMcp.Source.NwlNetworks.List(updated).Count : position;
                    return updated;
            }
        }, new PlcCodeWriteOptions(dryRun, allowInputFlagMismatch, allowRemoval,
            Scope: () => affected is { } n ? new TwinCatMcp.Source.GraphicalEditScope(op!, n) : null)
        {
            ExpectedHash = expectedBodyHash,
            RestoreOnMismatch = restoreOnMismatch,
            Precondition = byId
                ? body =>
                {
                    if (!TwinCatMcp.Source.NwlNetworks.IsNwl(body))
                        return null; // refused with its own message by the edit
                    var (index, conflict) = PlcWriteProtocol.CheckNetwork(body, networkId!, expectedNetworkHash);
                    byIdIndex = index;
                    return conflict;
                }
                : null,
        }, decision.Reason, cancellationToken);
        AuditOutcome(safety, "EditPlcObjectNetwork", treePath, dryRun, result);

        var shaped = PreviousToFile(result, treePath, "implementation", toFile: true);
        var warnings = hints.Count > 0 ? [.. hints, .. shaped.Warnings ?? []] : shaped.Warnings;
        return Serialize(new
        {
            shaped.Applied, shaped.Succeeded, shaped.TreePath, Operation = op, Network = affected, NetworkId = networkId, shaped.SafetyReason, shaped.Error,
            shaped.Conflict, shaped.CurrentHash, shaped.CurrentView, shaped.Blocked, shaped.BlockingDialog, shaped.MayHaveApplied,
            shaped.Verified, shaped.StoredState, shaped.StoredLength, shaped.OnDisk, shaped.File, shaped.Attempts, Warnings = warnings,
            shaped.Repairs, shaped.Removals, shaped.RemovalCount,
            shaped.Sha256Before, shaped.Sha256After, shaped.Changed, shaped.Diff, shaped.Counts, shaped.XmlChangedOutsideView, shaped.ChangedOutsideView,
            shaped.StoredDiff, shaped.RestoreState, shaped.BackupPath, shaped.OpenEditors, shaped.PreviousTextFile,
            // Only below the inline limit, or when the file for the previous body could not be written.
            shaped.PreviousText,
        });
    }

    [McpServerTool, Description("Changes the declaration and the implementation of ONE PLC object as one transaction. Give a new declaration, a new implementation " +
        "(the whole body: ST or graphical XML), networkOperations (FBD/LD: replace, insert or delete networks, applied in order), elementOperations (FBD/LD, as " +
        "edit_plc_network_elements), cfcOperations (CFC, as edit_cfc_elements) or sfcOperations (SFC, as edit_sfc_chart), or a declaration with one of them. " +
        "A new function block instance for cfc_add_box or add_fb_call goes into the declaration of the same call. " +
        "Pass expectedDeclarationHash and expectedImplementationHash from the read. " +
        "Steps: both parts are checked first (hashes, format, rules, removals), so a refusal writes nothing; one backup holds the object and all its parts (BackupPath); " +
        "the declaration is written first, then the implementation, each through the verified write (read-back, file check, other members protected); both are read back. " +
        "verify=check runs CheckAllObjects before and after the writes, and verify=build runs CheckAllObjects before them and builds after them; NewErrors lists the errors that are new and belong to the object " +
        "(its file, or its name in the message; never a message of another PLC project), OtherNewErrors the new errors elsewhere. The check covers the object's PLC project " +
        "and a build the whole solution, so with verify=build errors of other PLC projects are in OtherNewErrors even when they are old. If the check before the write did not show all its messages in time, errors of the object " +
        "that may be old go to PossiblyPreExistingErrors, Passed is null, nothing is rolled back for them and the edit is kept. CheckAllObjects does not save. A build SAVES the project first (measured), so with " +
        "verify=build the edited text reaches the disk even when it is rolled back afterwards; Persistence says what was saved. " +
        "rollbackOnError (default true): when a write fails or NewErrors is not empty, every part the edit wrote is written back, but only while it still holds what the edit wrote; " +
        "a part the edit did not write, or one changed in XAE after the write, is left as it is. Rollback says Restored, NotWritten, NotRestored or Unknown per part. " +
        "If a part cannot be restored, ObjectBlocked=true and every further write to the object in this session is refused until restore_plc_object_backup restores BackupPath " +
        "or read_plc_object_code reads the object again. save=true saves the project at the end as a reported step (Save). " +
        "Refused while XAE is logged in to the PLC. A dialog in XAE returns Blocked=true. dryRun=true runs the checks and returns both previews without writing. " +
        EscapingNote + "Not gated by the safety toggles — recorded to the audit log.")]
    public static async Task<string> EditPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        TwinCatMcp.Source.PlcProjectIndex index,
        [Description("Tree path of the object (POU, method, action, property accessor, GVL or DUT).")] string treePath,
        [Description("The complete new declaration. Omit to leave it.")] string? newDeclarationText = null,
        [Description("Absolute path of a strict UTF-8 file with the new declaration, instead of newDeclarationText.")] string? newDeclarationTextFile = null,
        [Description("The complete new implementation (ST, or graphical XML of the same storage format). Omit to leave it. Not together with networkOperations.")] string? newImplementationText = null,
        [Description("Absolute path of a strict UTF-8 file with the new implementation, instead of newImplementationText.")] string? newImplementationTextFile = null,
        [Description("FBD/LD only: network operations applied in order to the current body, instead of a whole body. Each names its network by networkId (recommended, with expectedNetworkHash) or network.")] PlcNetworkOperation[]? networkOperations = null,
        [Description("FBD/LD only: the operations of edit_plc_network_elements (rename_operand, set_pin_modifier, add_fb_call, ...), applied in order to the current body. Types and instances are checked against the new declaration when one is given.")] TwinCatMcp.Source.NwlElementOperation[]? elementOperations = null,
        [Description("CFC only: the operations of edit_cfc_elements (cfc_add_box, cfc_connect, cfc_delete_element, ...), applied in order to the current body. Instances are checked against the new declaration when one is given.")] TwinCatMcp.Source.CfcElementOperation[]? cfcOperations = null,
        [Description("SFC only: the operations of edit_sfc_chart (sfc_add_step_transition, sfc_rename_step, sfc_add_branch, ...), applied in order to the current chart.")] TwinCatMcp.Source.SfcOperation[]? sfcOperations = null,
        [Description("DeclarationHash from the read. A different current hash is a conflict and nothing is written.")] string? expectedDeclarationHash = null,
        [Description("ImplementationHash (Body.BodyHash for a graphical body) from the read. A different current hash is a conflict and nothing is written.")] string? expectedImplementationHash = null,
        [Description("FBD/LD/CFC/SFC: the number of removals the implementation may make, as RemovalCount from a dry run. For sfcOperations it also confirms their removals (instead of confirmRemovals).")] int? allowRemoval = null,
        [Description("none (default), check (CheckAllObjects before and after; does not save) or build (CheckAllObjects before, a build after the writes; the build saves the project first).")] string? verify = null,
        [Description("Write both parts back when a write fails or the verification finds new errors of the object. Default true.")] bool rollbackOnError = true,
        [Description("Save the project at the end (save_project) and report it in Save. Default false.")] bool save = false,
        [Description("Run the checks and return both previews without writing. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var declaration = newDeclarationText is null && newDeclarationTextFile is null ? null
            : TwinCatMcp.Source.ToolFilePaths.TextOrFile(newDeclarationText, newDeclarationTextFile, nameof(newDeclarationText), nameof(newDeclarationTextFile));
        var body = newImplementationText is null && newImplementationTextFile is null ? null
            : TwinCatMcp.Source.ToolFilePaths.TextOrFile(newImplementationText, newImplementationTextFile, nameof(newImplementationText), nameof(newImplementationTextFile));
        var bodyKinds = (body is not null ? 1 : 0) + (networkOperations is { Length: > 0 } ? 1 : 0) + (elementOperations is { Length: > 0 } ? 1 : 0) +
                        (cfcOperations is { Length: > 0 } ? 1 : 0) + (sfcOperations is { Length: > 0 } ? 1 : 0);
        if (bodyKinds > 1)
            throw new ArgumentException("Give one of a new implementation, networkOperations, elementOperations, cfcOperations or sfcOperations.");
        if (declaration is null && bodyKinds == 0)
            throw new ArgumentException("Give newDeclarationText, newImplementationText, networkOperations, elementOperations, cfcOperations or sfcOperations (or their file variants).");
        var elementOps = elementOperations is { Length: > 0 } ? TwinCatMcp.Source.NwlEditor.Normalize(elementOperations) : null;
        var cfcOps = cfcOperations is { Length: > 0 } ? TwinCatMcp.Source.CfcEditor.Normalize(cfcOperations) : null;
        var sfcOps = sfcOperations is { Length: > 0 } ? TwinCatMcp.Source.SfcEditor.Normalize(sfcOperations) : null;
        var mode = PlcEditTransaction.ParseVerify(verify);

        IReadOnlyList<PlcNetworkOperation>? operations = null;
        if (networkOperations is { Length: > 0 })
            operations = PlcEditTransaction.Normalize(networkOperations.Select((op, i) =>
            {
                if (op.NetworkXml is not null && op.NetworkXmlFile is not null)
                    throw new ArgumentException($"networkOperations[{i}]: give networkXml or networkXmlFile, not both.");
                return op.NetworkXmlFile is null ? op
                    : op with { NetworkXml = TwinCatMcp.Source.ToolFilePaths.TextOrFile(null, op.NetworkXmlFile, "networkXml", "networkXmlFile"), NetworkXmlFile = null };
            }).ToList());

        var decision = safety.CheckAutomationOperation("EditPlcObject", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcEditResult(Applied: false, Succeeded: false, DryRun: false, treePath, decision.Reason, Error: null));

        TwinCatMcp.Source.GraphicalEditScope? scope = null;
        var hints = new List<string>();
        TwinCatMcp.Source.NwlEditResult? elementEdit = null;
        TwinCatMcp.Source.CfcEditResult? cfcEdit = null;
        TwinCatMcp.Source.SfcEditResult? sfcEdit = null;
        var declarations = elementOps is null && cfcOps is null ? null : await PlcSymbolContexts.DeclarationsAsync(session, treePath, declaration, cancellationToken);
        var symbols = declarations is null ? null : PlcSymbolContexts.ForDeclarations(declarations, index);
        var sfcCode = sfcOps is null ? null : PlcChartElementTools.SfcCode(index, treePath);
        var build = elementOps is null ? null : await session.TwinCatBuildNumberAsync(cancellationToken);
        var request = new PlcEditRequest
        {
            Declaration = declaration,
            Implementation = body is not null ? _ => body
                : operations is not null ? current =>
                {
                    hints.Clear();
                    return PlcEditTransaction.ApplyNetworkOperations(current, operations, treePath, hints, out scope);
                }
                : elementOps is not null ? current =>
                {
                    if (!TwinCatMcp.Source.NwlNetworks.IsNwl(current))
                        throw new ArgumentException($"'{treePath}' has no FBD/LD body; element operations work on FBD/LD only.");
                    elementEdit = TwinCatMcp.Source.NwlEditor.Apply(current, elementOps, symbols, build);
                    scope = elementEdit.Scope;
                    return elementEdit.Body;
                }
                : cfcOps is not null ? current =>
                {
                    cfcEdit = PlcChartElementTools.ApplyCfc(treePath, current, cfcOps, symbols!, PlcChartElementTools.JoinDeclarations(declarations!));
                    return cfcEdit.Body;
                }
                : sfcOps is not null ? current =>
                {
                    sfcEdit = PlcChartElementTools.ApplySfc(treePath, current, sfcOps, sfcCode, allowRemoval);
                    return sfcEdit.Body;
                }
                : null,
            ImplementationPrecondition = operations is not null ? current => PlcEditTransaction.CheckNetworks(current, operations)
                : elementOps is not null ? current => PlcNetworkElementTools.CheckNetworks(current, elementOps)
                : null,
            Scope = operations is null && elementOps is null ? null : () => scope,
            ExpectedDeclarationHash = expectedDeclarationHash,
            ExpectedImplementationHash = expectedImplementationHash,
            AllowRemoval = allowRemoval,
            // SFC operations confirm their removals themselves (confirmRemovals), or allowRemoval does.
            ConfirmedRemovals = sfcOps is null ? null : () => sfcEdit?.RemovalCount is > 0 ? sfcEdit.RemovalCount : null,
            Verify = mode,
            RollbackOnError = rollbackOnError,
            Save = save,
            DryRun = dryRun,
        };
        var result = await session.EditPlcObjectAsync(treePath, request, decision.Reason, cancellationToken);
        if (hints.Count > 0)
            result = result with { Warnings = [.. hints, .. result.Warnings ?? []] };
        if (elementEdit is not null)
            result = result with { Notes = elementEdit.Notes, Unchecked = elementEdit.Unchecked.Count > 0 ? elementEdit.Unchecked : null };
        if (cfcEdit is not null)
            result = result with
            {
                Notes = [.. cfcEdit.Notes, .. cfcEdit.NewElementIds.Count > 0 ? [$"New element Ids: {string.Join(", ", cfcEdit.NewElementIds)}."] : Array.Empty<string>()],
                Unchecked = cfcEdit.Unchecked.Count > 0 ? cfcEdit.Unchecked : null,
            };
        if (sfcEdit is not null)
            result = result with { Notes = [.. sfcEdit.Notes, .. sfcEdit.References.Select(r => "Reference (not changed): " + r)] };
        // Large previous texts go to files, as for the single-part writes.
        result = result with
        {
            Declaration = result.Declaration is null ? null : PreviousToFile(result.Declaration, treePath, "declaration", toFile: newDeclarationTextFile is not null),
            Implementation = result.Implementation is null ? null : PreviousToFile(result.Implementation, treePath, "implementation", toFile: newImplementationTextFile is not null || operations is not null || elementOps is not null || cfcOps is not null || sfcOps is not null),
        };
        safety.RecordOutcome("EditPlcObject", treePath, PlcWriteProtocol.AuditDetails(dryRun,
            result.Implementation?.Sha256Before ?? result.Declaration?.Sha256Before, result.ImplementationHash ?? result.DeclarationHash, result.BackupPath,
            dryRun ? result.Conflict ? "dry run: conflict" : result.Succeeded ? "dry run: accepted" : "dry run: refused"
            : result.Conflict ? "conflict" : result.Blocked ? "blocked by a dialog" : result.ObjectBlocked ? "rollback incomplete"
            : result.RolledBack ? "rolled back" : result.Succeeded ? $"verified{(mode == PlcVerifyMode.None ? "" : $", {mode.ToString().ToLowerInvariant()} passed")}"
            : result.Applied ? "failed, kept" : "refused",
            "edit"));
        return Serialize(result);
    }

    /// <summary>
    /// Moves the text from before a write into a file when the new text came from a file (or was a single network):
    /// the caller chose not to pass a large body through the conversation, so it is not sent back that way either.
    /// </summary>
    internal static PlcCodeWriteResult PreviousToFile(PlcCodeWriteResult result, string treePath, string aspect, bool toFile)
    {
        // Whenever there is a previous text it is kept, whether or not the write went through: after a failed
        // verification it is the only copy of the body from before, and a dry run returns the current text this way.
        if (!toFile || result.PreviousText is null)
            return result;
        var graphical = XaeShellSession.GraphicalLanguage(result.PreviousText) is not null;
        try
        {
            var file = TwinCatMcp.Source.ToolFilePaths.WriteOutput(null, $"{treePath.Split('^')[^1]}-previous-{aspect}",
                aspect == "declaration" ? ".txt" : graphical ? ".xml" : ".st", result.PreviousText);
            return result with { PreviousText = null, PreviousTextFile = file };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Keep the previous text inline rather than lose it.
            return result with { Warnings = [.. result.Warnings ?? [], $"The previous text could not be saved to a file ({ex.Message}); it is returned inline."] };
        }
    }

    [McpServerTool, Description("Deletes a PLC object (POU/GVL/DUT/folder, with all its children) from the open project's tree. " +
        "Before the delete a backup is saved under %LOCALAPPDATA%\\TwinCatMcp\\plc-backup (BackupPath): the declaration and implementation of the object and of every " +
        "child (actions, methods, properties, accessors, transitions) read from XAE, the object's native file, a PLCopen export and manifest.json. For a folder the backup " +
        "holds the texts and the native files of the objects in it. Restorable says whether restore_plc_object_backup can recreate it (dry run first): only a POU, GVL or DUT " +
        "that owns its native file can. A deleted folder or member (action, method, property, transition) is not recreated; its backup is for recreating it by hand. " +
        "Items without text (visualizations, text lists) are listed in Warnings. A folder too large for a complete backup is refused. Parts lists what goes. " +
        "Variables with %I/%Q addresses are listed in Warnings: their I/O links live in the " +
        "system project and may not survive a delete and restore. Pass expectedDeclarationHash / expectedImplementationHash from the read: if the object changed since, the result " +
        "is Conflict=true and nothing is deleted. Refused while XAE is logged in to the PLC. Run SaveProject afterwards. Not gated by the safety toggles — recorded to the audit log. " +
        "Pass dryRun=true to see what would be deleted, with the hashes, without deleting anything.")]
    public static async Task<string> DeletePlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object to delete, as reported by GetProjectTree, e.g. 'TIPC^MyPlcProject^MyPlcProject Project^POUs^OldPou'.")] string treePath,
        [Description("If true, resolve the object, list its parts and hashes and report the safety decision, without deleting anything. Default false.")] bool dryRun = false,
        [Description("DeclarationHash from the read; a different current hash is a conflict.")] string? expectedDeclarationHash = null,
        [Description("ImplementationHash (Body.BodyHash for a graphical body) from the read; a different current hash is a conflict.")] string? expectedImplementationHash = null,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("DeletePlcObject", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcDeleteResult(Applied: false, Succeeded: false, treePath, decision.Reason, Error: null, Detail: null));

        var result = await session.DeletePlcObjectAsync(treePath, new PlcDeleteOptions(dryRun, expectedDeclarationHash, expectedImplementationHash),
            decision.Reason, cancellationToken);
        safety.RecordOutcome("DeletePlcObject", treePath, PlcWriteProtocol.AuditDetails(dryRun, result.ImplementationHash ?? result.DeclarationHash, null, result.BackupPath,
            result.Conflict ? "conflict" : result.Blocked ? "blocked by a dialog" : dryRun ? result.Succeeded ? "dry run: accepted" : "dry run: refused"
            : result.Succeeded ? "deleted" : result.Applied ? "unknown" : "refused", "delete"));
        return Serialize(result);
    }

    [McpServerTool, Description("Restores a PLC object from a backup that write_plc_object_declaration, write_plc_object_implementation, edit_plc_object_network or " +
        "delete_plc_object took (their BackupPath). dryRun is true by default: the result lists per part (the object and each child) and aspect (declaration, implementation) " +
        "whether it would be written, is unchanged, is missing or is refused, with a Diff from the current text to the backup. With dryRun=false the current state is backed up " +
        "first (PreRestoreBackupPath), then each differing text is written back through the verified write pipeline (exact text, read back); Parts says Restored, NotRestored " +
        "or Unknown per part, and after an Unknown part nothing more of the object is written. A body is never replaced by another language. A deleted object is recreated only " +
        "by a route the probes proved to give back the same object: importing its native file from the backup (route native-import, for a POU, GVL or DUT; GuidRestored says " +
        "whether the GUID came back). A deleted member (action, method, property, transition) or folder is refused: the backup's parts folder holds the texts. " +
        "Refused while XAE is logged in. Run SaveProject afterwards. Recorded to the audit log.")]
    public static async Task<string> RestorePlcObjectBackup(
        XaeShellSession session,
        SafetyGate safety,
        [Description("The BackupPath a write or delete returned (a folder under the PLC backup root), or the folder's name.")] string backupPath,
        [Description("Plan the restore and show the diffs without writing. Default TRUE: pass false to restore.")] bool dryRun = true,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("RestorePlcObjectBackup", backupPath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcRestoreResult(false, false, dryRun, backupPath, null, "refused", null, decision.Reason, []));

        var result = await session.RestorePlcObjectBackupAsync(backupPath, dryRun, decision.Reason, cancellationToken);
        safety.RecordOutcome("RestorePlcObjectBackup", result.TreePath ?? backupPath, PlcWriteProtocol.AuditDetails(dryRun, null, null, result.BackupPath,
            dryRun ? $"dry run: {(result.Succeeded ? "restorable" : "refused")}"
                : result.Succeeded ? "restored" : string.Join(", ", result.Parts.GroupBy(p => p.State).Select(g => $"{g.Count()} {g.Key}")),
            $"restore ({result.Route})"));
        return Serialize(result);
    }

    [McpServerTool, Description("Imports a PLCopen XML file into a PLC project. PLCopen is the route for NEW objects and for moving objects between projects, " +
        "not for editing an existing diagram: the import converts graphical bodies (Ids renumbered, type caches cleared, EN/ENO dropped) and on 3.1.4024 rebuilds " +
        "declarations; edit an existing body with WritePlcObjectImplementation or EditPlcObjectNetwork. Objects land at the folders the file records " +
        "(relative to the PLC project root); targetFolder puts them all under one folder (a staged copy is imported, the file is not changed). " +
        "The file is read first (strict UTF-8 or UTF-16 with BOM, well-formed, a PLCopen <project>) and every object in it, also global variable lists, " +
        "data types, objects listed only in its project structure and library references, is compared with the whole PLC project tree. " +
        "onConflict says what happens to an object that exists already at its landing path: fail (default) refuses the import before XAE is called; " +
        "replace replaces it in place (TwinCAT 3.1.4026 and later only, function blocks only; it deletes children the file does not hold, which needs " +
        "allowChildRemoval=true; the project is saved first and every replaced object is backed up with its native file); skip leaves it as it is; " +
        "rename imports a copy named Name_1. A name used in another folder is always refused. An LD body that negates a box input fed by another box or a parallel branch, " +
        "or a box output, is refused on TwinCAT 3.1.4024 and when the build is not known: that import stores a box-fed negation without it (measured). dryRun=true returns the plan: landing path, conflict and " +
        "action per object, folders that would be created, and refusals; Succeeded=true when the import would run. After the import a post-check compares " +
        "the tree before and after: every object of the file must exist with its children and language and with the ST bodies of the file, no unexpected " +
        "Name_N object may appear, and nothing may be removed that the plan did not name; GUID changes and removed children are listed, and for replaced " +
        "objects the fingerprint of each part before and after. Succeeded only when the check passes. A failed replace restores each replaced object by " +
        "deleting it and importing its native file from the backup (the route measured to give back the same object); nothing is built or saved in between. " +
        "Variables with %I/%Q addresses in replaced objects are listed. Run SaveProject afterwards. Not gated by the safety toggles; recorded to the audit log.")]
    public static async Task<string> ImportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the target PLC project (any path inside it works), e.g. 'TIPC^MyPlcProject^MyPlcProject Project'.")] string? plcProjectTreePath = null,
        [Description("Absolute path of the PLCopen XML file to import (from a previous ExportPlcObject).")] string? exportFilePath = null,
        [Description("If true, check the file and plan the import against the tree, without importing anything. Default false.")] bool dryRun = false,
        [Description("What to do with an object that exists already at its landing path: fail (default), replace, skip or rename.")] string onConflict = "fail",
        [Description("Optional folder (caret path relative to the PLC project, e.g. 'POUs^Imported') to put every object of the file under.")] string? targetFolder = null,
        [Description("Replace only: accept that the replace deletes children (actions, methods, properties) that the file does not hold. Default false.")] bool allowChildRemoval = false,
        [Description("Replace only: after a failed post-check, restore the replaced objects from their backups. Default true.")] bool restoreOnFailure = true,
        [Description("Old name of plcProjectTreePath; still accepted.")] string? parentTreePath = null,
        CancellationToken cancellationToken = default)
    {
        var project = string.IsNullOrWhiteSpace(plcProjectTreePath) ? parentTreePath : plcProjectTreePath;
        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(exportFilePath))
            return Serialize(new PlcImportResult(false, false, "Give plcProjectTreePath and exportFilePath. Nothing was imported.", "", null));
        var decision = safety.CheckAutomationOperation("ImportPlcObject", $"{project} <- {exportFilePath}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcImportResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        var result = await session.ImportPlcObjectAsync(project, exportFilePath,
            new PlcImportOptions(dryRun, onConflict, targetFolder, allowChildRemoval, restoreOnFailure), decision.Reason, cancellationToken);
        if (!dryRun && result.Applied)
            safety.RecordOutcome("ImportPlcObject", project, PlcWriteProtocol.AuditDetails(false, null, null,
                result.Backups is { Count: > 0 } b ? string.Join(";", b.Select(x => x.BackupPath)) : null,
                result.Succeeded ? "post-check passed" : "post-check failed" + (result.Restore is { } r ? $"; restore: {string.Join(", ", r.GroupBy(p => p.State).Select(g => $"{g.Count()} {g.Key}"))}" : ""),
                $"PLCopen import, onConflict={onConflict}"));
        return Serialize(result);
    }

    [McpServerTool, Description("Exports PLC objects (POUs, GVLs, DUTs, folders) to a PLCopen XML file, the supported way to move objects to another project. " +
        "Several tree paths of one PLC project may be joined with ';'. The PLC project node itself exports the whole project, only with exportWholeProject=true. " +
        "Tree path segments containing '.' or ';' are refused, because the PLCopen selection uses them as separators. Each object is exported with its actions, " +
        "methods and properties. XAE writes to a temp file next to the target; the file is then compared with the tree, and a missing object or child fails " +
        "the export, with the list. Declarations the file holds only as PLCopen variables (no plain text: comments, pragmas and access modifiers are lost on " +
        "import; TwinCAT 3.1.4024 never writes plain text) are named in Warnings, or fail the export with requirePlainText=true. Only a complete file is moved " +
        "into place. On TwinCAT 3.1.4024, and when the build is not known, Warnings names every LD negation on a box input fed by another box: that export " +
        "drops or moves it (measured), so importing the file gives different logic. " +
        "The target must be an absolute local path outside the PLC project folders, without a TwinCAT file extension; an existing file is refused " +
        "unless overwrite=true. Returns the manifest: objects, children, languages, folders, GUIDs and hashes. dryRun=true resolves the selection, checks " +
        "the target and lists what the file should hold. Not gated by the safety toggles; recorded to the audit log (it writes to disk).")]
    public static async Task<string> ExportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object or folder to export, as reported by GetProjectTree; several joined with ';'.")] string treePath,
        [Description("Absolute path of the PLCopen XML file to write (conventionally '.xml').")] string exportFilePath,
        [Description("If true, check the selection and the target and report what would be exported, without writing anything. Default false.")] bool dryRun = false,
        [Description("Replace the file if it exists. Default false: an existing file is refused.")] bool overwrite = false,
        [Description("Required to export the whole PLC project (treePath is the PLC project node). Default false.")] bool exportWholeProject = false,
        [Description("Fail when a declaration is not in the file as plain text, instead of warning. Default false.")] bool requirePlainText = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ExportPlcObject", $"{treePath} -> {exportFilePath}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcExportResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ExportPlcObjectAsync(treePath, exportFilePath, overwrite, dryRun, decision.Reason, cancellationToken, exportWholeProject, requirePlainText));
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

    // Relaxed escaping: graphical XML is returned without six-character unicode escapes (see PlcToolJson).
    private static string Serialize<T>(T value) => TwinCatMcp.Source.PlcToolJson.Serialize(value);
}
