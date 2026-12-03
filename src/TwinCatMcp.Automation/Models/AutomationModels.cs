namespace TwinCatMcp.Automation.Models;

/// <summary>A running shell identified by its exact ROT moniker, including its process ID.</summary>
public sealed record XaeShellInstance(string InstanceId, string ProgId, int ProcessId, int Bitness, string? SolutionPath);

/// <summary>Whether automation owns the IDE or has borrowed an existing interactive instance.</summary>
public sealed record XaeShellConnection(bool Connected, bool OwnsInstance, XaeShellInstance? Instance, string? SolutionPath);

/// <summary>Result of opening (or reporting on) the XAE Shell project.</summary>
/// <param name="Error">Why the requested change of state was refused (close_project with unsaved work).</param>
/// <param name="Unsaved">Documents and written objects that are not on disk.</param>
public sealed record ProjectInfo(bool Open, string? Path, string? FullName, string? Error = null, IReadOnlyList<string>? Unsaved = null);

/// <summary>Outcome of a build or clean operation.</summary>
/// <param name="WrittenObjectWarnings">Objects this session wrote whose text is empty, changed or not in their file now.</param>
/// <param name="WrittenCodeLost">True when one of those is a loss (empty, reverted to the text from before the write, object gone, not in the file): the build ran without the code that was written, whatever <see cref="Succeeded"/> says.</param>
public sealed record BuildResult(bool Succeeded, int ErrorCount, int WarningCount, IReadOnlyList<BuildErrorInfo> Errors,
    IReadOnlyList<string>? WrittenObjectWarnings = null, bool? WrittenCodeLost = null);

/// <summary>One build error/warning entry as reported by the IDE's error list.</summary>
public sealed record BuildErrorInfo(string Severity, string Description, string? Project, string? FileName, int Line);

/// <summary>One I/O device under the project's "I/O Configuration^I/O Devices" ('TIID') tree node.</summary>
/// <param name="DisabledState">TwinCAT's DISABLED_STATE: 0 enabled, 1 disabled, 2 disabled because a parent is.</param>
public sealed record IoDevice(string Name, bool Enabled, string? TreePath = null, int? ChildCount = null, int? DisabledState = null);

/// <summary>Outcome of a gated automation operation — including the <see cref="TwinCatMcp.Safety.SafetyDecision"/> that gated it.</summary>
/// <param name="Warnings">Findings that do not fail the operation (save_project: written objects that changed, documents still unsaved).</param>
public sealed record AutomationOperationResult(bool Applied, bool Succeeded, string? Error, string SafetyReason, string? Detail,
    IReadOnlyList<string>? Warnings = null);

/// <summary>One node in a PLC project's object tree (folder, POU, GVL, DUT, ...), with its children.</summary>
public sealed record PlcTreeNode(string Name, string TreePath, string Kind, IReadOnlyList<PlcTreeNode> Children);

/// <summary>
/// Outcome of creating a new PLC object (POU/GVL/DUT/folder) directly in the project tree via the
/// Automation Interface — a successful creation here means the object is already registered with the
/// IDE (correct GUID/.xti sync), so <see cref="TreePath"/> and <see cref="Guid"/> reflect the real,
/// IDE-recognized object.
/// </summary>
public sealed record PlcObjectCreationResult(
    bool Applied,
    bool Succeeded,
    string? TreePath,
    string? Guid,
    string SafetyReason,
    string? Error,
    string? Kind = null,
    IReadOnlyList<string>? Children = null,
    string? File = null,
    IReadOnlyList<string>? Warnings = null);

/// <summary>
/// Result of resolving a tree path via LookupTreeItem without touching anything — used by mutation
/// tools' dryRun mode so a caller can validate a path before committing to a real, gated call.
/// </summary>
public sealed record TreePathValidation(bool Exists, string? TreePath, string? Kind, string? Error);

/// <summary>
/// Declaration/implementation text of a PLC tree item, read live from the IDE's in-memory project —
/// the source of truth while a session is open. <see cref="Implementation"/> is null for items that
/// have no executable body (GVLs/DUTs are declaration-only).
/// </summary>
/// <param name="ImplementationLanguage">"ST", or a graphical language ("FBD", "LD", "SFC", "CFC") whose Implementation is XML.</param>
/// <param name="ImplementationView">For a graphical body: its logic rendered as ST-like text (read-only).</param>
/// <param name="Networks">The networks of an FBD/LD body, when asked for.</param>
/// <param name="Network">The number of the single network returned in Implementation, when one was selected.</param>
/// <param name="ImplementationFile">The file the implementation was written to instead of being returned.</param>
/// <param name="DeclarationFile">The file the declaration was written to instead of being returned.</param>
/// <param name="ImplementationLength">Characters of the implementation as returned or written to the file.</param>
/// <param name="NotRenderedCount">For a graphical body: how many stored values with a meaning ImplementationView does not show (listed in its NOT RENDERED footer).</param>
public sealed record PlcObjectCodeResult(bool Succeeded, string TreePath, string? Kind, string? Declaration, string? Implementation, string? Error,
    string? ImplementationLanguage = null, string? ImplementationView = null,
    IReadOnlyList<TwinCatMcp.Source.NwlNetworkInfo>? Networks = null, int? Network = null,
    TwinCatMcp.Source.CodeFileInfo? ImplementationFile = null, TwinCatMcp.Source.CodeFileInfo? DeclarationFile = null, int? ImplementationLength = null,
    int? NotRenderedCount = null, TwinCatMcp.Source.GraphicalBodyInfo? Body = null, string? Notice = null);

/// <summary>
/// Outcome of writing declaration/implementation text through the Automation Interface.
/// <see cref="PreviousText"/> carries the text as it was before the write (or, on dryRun, the current
/// text) so every write is self-documenting and recoverable from the transcript.
/// </summary>
/// <param name="Applied">The object's text changed. After a failed verification it tells whether the IDE now holds something other than before.</param>
/// <param name="Succeeded">The text was written AND read back from the IDE object unchanged (dry run: the write would be accepted).</param>
/// <param name="Verified">The read-back through a new tree lookup equals what was written.</param>
/// <param name="StoredState">"match", or what the object holds instead: "empty", "unchanged" (the previous text) or "different".</param>
/// <param name="StoredLength">Characters the IDE object holds after the write.</param>
/// <param name="OnDisk">Whether the object's file holds the text as well; null when the file is unknown.</param>
/// <param name="File">The file that stores the object.</param>
/// <param name="Attempts">Times the text was set (2 when the first read-back showed that it had not landed).</param>
/// <param name="PreviousTextFile">The file holding the text from before the write, when it is not returned inline.</param>
/// <param name="Repairs">Graphical bodies: what the server changed in the inserted or changed parts before writing (Ids, list typing, TypeList, ...).</param>
/// <param name="Removals">Graphical bodies: what the edit removes, by network and operand name (or CFC element).</param>
/// <param name="RemovalCount">Graphical bodies: the number to pass as allowRemoval when the removals are intended.</param>
public sealed record PlcCodeWriteResult(bool Applied, bool Succeeded, string TreePath, string? PreviousText, string SafetyReason, string? Error,
    bool Verified = false, string? StoredState = null, int? StoredLength = null, bool? OnDisk = null, string? File = null, int Attempts = 0,
    IReadOnlyList<string>? Warnings = null, TwinCatMcp.Source.CodeFileInfo? PreviousTextFile = null,
    IReadOnlyList<string>? Repairs = null, IReadOnlyList<string>? Removals = null, int? RemovalCount = null);
