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
        CancellationToken cancellationToken = default)
    {
        var result = await session.ReadPlcObjectCodeAsync(treePath, cancellationToken);
        if (!result.Succeeded)
            return Serialize(result);
        var shaped = TwinCatMcp.Source.PlcCodeOutput.Shape(treePath.Split('^')[^1], result.Declaration, result.Implementation,
            new TwinCatMcp.Source.CodeReadOptions(includeGraphicalXml, minifyGraphicalXml, network, listNetworks, toFile, outputDirectory, includeView, inlineLargeBody));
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
        });
    }

    private const string VerifiedWriteNote =
        "VERIFIED: after the write the object's file is saved in XAE, the text is read back from the IDE through a new tree lookup and compared with what was written, " +
        "and the file on disk is checked. Succeeded=true means the read-back matched (Verified, StoredState 'match', StoredLength); otherwise Succeeded=false and " +
        "Error says what the object holds now (empty, the previous text, or different text) — never assume a write landed without Succeeded=true. " +
        "OnDisk tells whether the file holds the text too (null with a Warning when the object's file could not be determined: then nothing was saved or checked on disk). " +
        "Applied=true with StoredState 'unknown' means the text was set but could not be read back; PreviousText (or PreviousTextFile) still holds the text from before. " +
        "A newly created object can be written at once. ";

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
        "returns. " + VerifiedWriteNote +
        "Call SaveProject afterwards (project files; it also re-checks every written object) and BuildProject to validate. Pass dryRun=true to preview the " +
        "change without writing anything. Not gated by the safety toggles — always permitted, recorded to the audit log.")]
    public static async Task<string> WritePlcObjectDeclaration(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object, as reported by GetProjectTree.")] string treePath,
        [Description("The complete new declaration text, replacing the existing block verbatim. Give this or newDeclarationTextFile.")] string? newDeclarationText = null,
        [Description("If true, validate the tree path and return the current text (PreviousText; with newDeclarationTextFile as PreviousTextFile) without writing to the project. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .txt, .st or .xml file holding the new declaration, instead of newDeclarationText. Strict UTF-8 (or UTF-16 with BOM): an ANSI/Windows-1252 file is refused. The file is only read; the previous declaration is then returned as a file too (PreviousTextFile).")] string? newDeclarationTextFile = null,
        CancellationToken cancellationToken = default)
    {
        var text = TwinCatMcp.Source.ToolFilePaths.TextOrFile(newDeclarationText, newDeclarationTextFile, nameof(newDeclarationText), nameof(newDeclarationTextFile));
        // A dry run never mutates (it resolves the path and returns the current text), so it proceeds
        // regardless of the safety verdict — the verdict still rides along in SafetyReason so the
        // caller learns whether the real write would be allowed.
        var decision = safety.CheckAutomationOperation("WritePlcObjectDeclaration", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: false, text, dryRun, decision.Reason, cancellationToken);
        return Serialize(PreviousToFile(result, treePath, "declaration", toFile: newDeclarationTextFile is not null));
    }

    [McpServerTool, Description("Replaces the implementation body (the executable code) of a POU, method, action or property accessor through the open XAE session's Automation " +
        "Interface — the change lands in the IDE's project, exactly as if typed in the editor. GVLs and DUTs have no implementation " +
        "and will be rejected. PREFER this over the file-based WritePouImplementation whenever an XAE session has the project open: direct " +
        "file edits are invisible to the IDE and get overwritten on its next save. " + VerifiedWriteNote +
        "Call SaveProject afterwards (project files; it also re-checks every written object) and BuildProject to validate. Pass dryRun=true to preview the change without writing anything. " +
        "Graphical bodies (FBD/LD/SFC/CFC): write the edited XML from ReadPlcObjectCode(includeGraphicalXml=true) — same storage format only " +
        "(FBD and LD share NWL; DefaultViewMode picks the editor view). ST text never replaces a diagram; malformed XML is refused. Minified XML is accepted " +
        "(it is given line breaks before it goes to XAE, which would otherwise alter empty values). For large diagrams pass newImplementationTextFile " +
        "(e.g. the file from ReadPlcObjectCode toFile=true, edited) or change one network with EditPlcObjectNetwork. " + EscapingNote +
        "A graphical write makes XAE reload the whole POU file from disk; the tool saves pending text of that file first, compares every other " +
        "member (actions, methods, properties) before and after, writes back text that reverted and fails if something could not be put back. " +
        GraphicalChecksNote +
        "Write status by language: FBD and LD are checked as above. CFC is checked for Ids, connections, box texts and removals; the meaning of execution order " +
        "and of some element kinds is not yet confirmed, so build after a CFC write. SFC: only attribute values of the stored chart may change (step names, transition conditions, flags; each change is listed in Warnings); a body that adds or removes a step, transition, branch, jump or action is refused. " +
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
        [Description("If true, run all checks and return the current text (PreviousText; with newImplementationTextFile as PreviousTextFile) without writing to the project. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .st, .txt or .xml file holding the new implementation (ST or graphical XML), instead of newImplementationText. Strict UTF-8 (or UTF-16 with BOM): an ANSI/Windows-1252 file is refused, because its non-ASCII characters would be damaged. No network (\\\\server\\share) or \\\\?\\ paths. The file is only read; the previous body is then returned as a file too (PreviousTextFile).")] string? newImplementationTextFile = null,
        [Description("No longer has an effect: a box with fewer InputFlags entries than inputs is always refused, because the POU then drops out of the compile and the export. Kept so existing calls still work.")] bool allowInputFlagMismatch = false,
        [Description("FBD/LD/CFC: the number of removals the write may make (networks, boxes, operands, box inputs; CFC elements and connections). Run with dryRun=true first: RemovalCount and Removals say what would go. Omit when nothing is to be removed.")] int? allowRemoval = null,
        CancellationToken cancellationToken = default)
    {
        var text = TwinCatMcp.Source.ToolFilePaths.TextOrFile(newImplementationText, newImplementationTextFile, nameof(newImplementationText), nameof(newImplementationTextFile));
        // Same read-only dry-run contract as WritePlcObjectDeclaration.
        var decision = safety.CheckAutomationOperation("WritePlcObjectImplementation", treePath);
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, _ => text,
            new PlcCodeWriteOptions(dryRun, allowInputFlagMismatch, allowRemoval), decision.Reason, cancellationToken);
        return Serialize(PreviousToFile(result, treePath, "implementation", toFile: newImplementationTextFile is not null));
    }

    [McpServerTool, Description("Changes ONE network of an FBD/LD body without sending the whole diagram: replace or delete a network, or insert a new one. " +
        "Read the network first with ReadPlcObjectCode(network='<number or title>') (or listNetworks=true for the list), edit its XML (one <o> element with a " +
        "NetworkItems list) and pass it back here; the rest of the body is kept as it is. The write goes through the same verified path as " +
        "WritePlcObjectImplementation (read-back comparison, file check, protection of the POU's other members, format rules, removal guard) and returns the same result fields; " +
        "the body from before the edit is saved to a file (PreviousTextFile) instead of being returned, also for a dry run and when the write could not be verified. " +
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
        CancellationToken cancellationToken = default)
    {
        var op = operation?.Trim().ToLowerInvariant();
        if (op is not ("replace" or "insert" or "delete"))
            throw new ArgumentException("operation must be replace, insert or delete.");
        var xml = op == "delete" ? null
            : TwinCatMcp.Source.ToolFilePaths.TextOrFile(networkXml, networkXmlFile, nameof(networkXml), nameof(networkXmlFile));
        if (op == "delete" && (networkXml is not null || networkXmlFile is not null))
            throw new ArgumentException("delete takes no network XML.");
        if (op != "insert" && string.IsNullOrWhiteSpace(network))
            throw new ArgumentException($"{op} needs network: the 1-based number, or the network's title or label.");
        var position = 0;
        if (op == "insert" && !string.IsNullOrWhiteSpace(network) && !int.TryParse(network.Trim(), out position))
            throw new ArgumentException("For insert, network is the number the new network gets (1 = first; 0 or omitted = append).");

        var decision = safety.CheckAutomationOperation("EditPlcObjectNetwork", $"{treePath}: {op} network {network ?? "(append)"}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        int? affected = null;
        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, body =>
        {
            if (!TwinCatMcp.Source.NwlNetworks.IsNwl(body))
                throw new ArgumentException($"'{treePath}' has no FBD/LD body (it is {XaeShellSession.GraphicalLanguage(body) ?? "ST"}); networks can only be edited in FBD/LD.");
            switch (op)
            {
                case "replace":
                    affected = TwinCatMcp.Source.NwlNetworks.ResolveIndex(body, network!);
                    return TwinCatMcp.Source.NwlNetworks.Replace(body, network!, xml!);
                case "delete":
                    affected = TwinCatMcp.Source.NwlNetworks.ResolveIndex(body, network!);
                    return TwinCatMcp.Source.NwlNetworks.Delete(body, network!);
                default:
                    var updated = TwinCatMcp.Source.NwlNetworks.Insert(body, position, xml!);
                    affected = position == 0 ? TwinCatMcp.Source.NwlNetworks.List(updated).Count : position;
                    return updated;
            }
        }, new PlcCodeWriteOptions(dryRun, allowInputFlagMismatch, allowRemoval,
            Scope: () => affected is { } n ? new TwinCatMcp.Source.GraphicalEditScope(op!, n) : null), decision.Reason, cancellationToken);

        var shaped = PreviousToFile(result, treePath, "implementation", toFile: true);
        return Serialize(new
        {
            shaped.Applied, shaped.Succeeded, shaped.TreePath, Operation = op, Network = affected, shaped.SafetyReason, shaped.Error,
            shaped.Verified, shaped.StoredState, shaped.StoredLength, shaped.OnDisk, shaped.File, shaped.Attempts, shaped.Warnings,
            shaped.Repairs, shaped.Removals, shaped.RemovalCount, shaped.PreviousTextFile,
            // Only when the file for the previous body could not be written.
            shaped.PreviousText,
        });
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

    [McpServerTool, Description("Imports a PLCopen XML file into the PLC project. PLCopen is the route for NEW objects and for moving objects " +
        "between projects, not for editing an existing diagram: the import converts graphical bodies and may change Ids and layout; edit an existing " +
        "body with WritePlcObjectImplementation or EditPlcObjectNetwork. Imported objects land at the paths recorded in the file (relative to the PLC " +
        "project root), not under the given parent. The file is read first: it must be strict UTF-8 (or UTF-16 with BOM), well-formed and a PLCopen " +
        "<project>; otherwise nothing is imported. dryRun=true reads the file, resolves the PLC project and returns Succeeded=true with what would " +
        "land where (Detail) and, in Warnings, objects that exist already at a landing path and declarations stored without their text. What XAE does " +
        "on a name conflict is not verified. Run SaveProject afterwards. Not gated by the safety toggles — recorded to the audit log.")]
    public static async Task<string> ImportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path identifying the target PLC project (any path inside it works), e.g. 'TIPC^MyPlcProject^MyPlcProject Project'.")] string parentTreePath,
        [Description("Absolute path of the PLCopen XML file to import (from a previous ExportPlcObject).")] string exportFilePath,
        [Description("If true, check the file and the target and report what would be imported, without importing anything. Default false.")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ImportPlcObject", $"{parentTreePath} <- {exportFilePath}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ImportPlcObjectAsync(parentTreePath, exportFilePath, dryRun, decision.Reason, cancellationToken));
    }

    [McpServerTool, Description("Exports a PLC object (POU/GVL/DUT/folder) from the project tree to a PLCopen XML file on disk — the supported " +
        "way to move an object to another project. The target must be an absolute local path outside the PLC project folders, without a TwinCAT " +
        "file extension (.TcPOU, .plcproj, ...); an existing file is refused unless overwrite=true. Tree path segments containing '.' or ';' are refused, " +
        "because the PLCopen selection uses them as separators. dryRun=true resolves the object, checks the target and returns Succeeded=true with what " +
        "would be written (Detail). Not gated by the safety toggles — recorded to the audit log (it writes to disk, like a source edit).")]
    public static async Task<string> ExportPlcObject(
        XaeShellSession session,
        SafetyGate safety,
        [Description("Tree path of the object to export, as reported by GetProjectTree.")] string treePath,
        [Description("Absolute path of the PLCopen XML file to write (conventionally '.xml').")] string exportFilePath,
        [Description("If true, check the object and the target and report what would be exported, without writing anything. Default false.")] bool dryRun = false,
        [Description("Replace the file if it exists. Default false: an existing file is refused.")] bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var decision = safety.CheckAutomationOperation("ExportPlcObject", $"{treePath} -> {exportFilePath}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new AutomationOperationResult(Applied: false, Succeeded: false, Error: null, decision.Reason, Detail: null));

        return Serialize(await session.ExportPlcObjectAsync(treePath, exportFilePath, overwrite, dryRun, decision.Reason, cancellationToken));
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
