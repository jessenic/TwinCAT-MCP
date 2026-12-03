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
/// <param name="DeclarationHash">SHA-256 of the declaration with line ends made LF and trailing line breaks dropped: pass it as expectedTextHash to write_plc_object_declaration.</param>
/// <param name="ImplementationHash">The same for an ST body; for a graphical body it equals Body.BodyHash. Pass it as expectedTextHash or expectedBodyHash to write_plc_object_implementation.</param>
public sealed record PlcObjectCodeResult(bool Succeeded, string TreePath, string? Kind, string? Declaration, string? Implementation, string? Error,
    string? ImplementationLanguage = null, string? ImplementationView = null,
    IReadOnlyList<TwinCatMcp.Source.NwlNetworkInfo>? Networks = null, int? Network = null,
    TwinCatMcp.Source.CodeFileInfo? ImplementationFile = null, TwinCatMcp.Source.CodeFileInfo? DeclarationFile = null, int? ImplementationLength = null,
    int? NotRenderedCount = null, TwinCatMcp.Source.GraphicalBodyInfo? Body = null, string? Notice = null,
    string? DeclarationHash = null, string? ImplementationHash = null, IReadOnlyList<TwinCatMcp.Source.NwlElementInfo>? Elements = null,
    IReadOnlyList<TwinCatMcp.Source.CfcElementInfo>? CfcElements = null, IReadOnlyList<TwinCatMcp.Source.SfcElementInfo>? SfcElements = null);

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
/// <param name="Conflict">The object (or the named network) is not the version the caller read: nothing was written. <see cref="CurrentHash"/> and <see cref="CurrentView"/> show what it is now.</param>
/// <param name="Sha256Before">Hash of the text before the write (the hash reads return).</param>
/// <param name="Sha256After">After a write: hash of the text read back. Dry run: the hash the text would have.</param>
/// <param name="Changed">Dry run: the write would change the code.</param>
/// <param name="Diff">Dry run: unified diff of the rendered view (per network for FBD/LD) or of the text; on a read-back mismatch the diff from before to what was asked for.</param>
/// <param name="Counts">Dry run: networks (or lines) added, removed and changed.</param>
/// <param name="XmlChangedOutsideView">Dry run: the XML changes but the rendered view does not.</param>
/// <param name="ChangedOutsideView">Dry run, FBD/LD: the networks whose XML changes while their view does not.</param>
/// <param name="StoredDiff">Read-back mismatch: diff from what was asked for to what is stored.</param>
/// <param name="BackupPath">The backup folder taken before the write (declaration and implementation of the object and every child, manifest.json).</param>
/// <param name="Blocked">XAE showed a dialog during the write; <see cref="BlockingDialog"/> names it. The server never answers it.</param>
/// <param name="MayHaveApplied">The state after the write could not be read back: the write may or may not have landed.</param>
/// <param name="RestoreState">restoreOnMismatch: "Restored", "NotRestored" or "Unknown".</param>
/// <param name="OpenEditors">Editors of the object's file that were open before the write.</param>
public sealed record PlcCodeWriteResult(bool Applied, bool Succeeded, string TreePath, string? PreviousText, string SafetyReason, string? Error,
    bool Verified = false, string? StoredState = null, int? StoredLength = null, bool? OnDisk = null, string? File = null, int Attempts = 0,
    IReadOnlyList<string>? Warnings = null, TwinCatMcp.Source.CodeFileInfo? PreviousTextFile = null,
    IReadOnlyList<string>? Repairs = null, IReadOnlyList<string>? Removals = null, int? RemovalCount = null,
    bool Conflict = false, string? CurrentHash = null, string? CurrentView = null,
    string? Sha256Before = null, string? Sha256After = null, bool? Changed = null, string? Diff = null, PlcChangeCounts? Counts = null,
    bool? XmlChangedOutsideView = null, IReadOnlyList<string>? ChangedOutsideView = null, string? StoredDiff = null,
    string? BackupPath = null, bool Blocked = false, string? BlockingDialog = null, bool MayHaveApplied = false, string? RestoreState = null,
    IReadOnlyList<string>? OpenEditors = null);

/// <summary>Outcome of delete_plc_object.</summary>
/// <param name="Parts">The object and its children (actions, methods, properties, accessors, transitions) that the delete removes.</param>
/// <param name="BackupPath">The backup folder: every part's declaration and implementation from the IDE, the native file, a PLCopen export and manifest.json.</param>
/// <param name="Conflict">The object is not the version the caller read: nothing was deleted.</param>
/// <param name="Restorable">Whether restore_plc_object_backup can recreate the object from the backup (false for a folder or a member).</param>
public sealed record PlcDeleteResult(bool Applied, bool Succeeded, string TreePath, string SafetyReason, string? Error, string? Detail,
    IReadOnlyList<string>? Parts = null, string? BackupPath = null, bool Conflict = false, string? CurrentHash = null,
    string? DeclarationHash = null, string? ImplementationHash = null, IReadOnlyList<string>? Warnings = null,
    bool Blocked = false, string? BlockingDialog = null, bool? Restorable = null);

/// <summary>One part of a restore.</summary>
/// <param name="Aspect">"declaration", "implementation" or "object".</param>
/// <param name="State">Dry run: "Write", "Unchanged", "Missing" or "Refused". Restore: "Restored", "NotRestored" or "Unknown".</param>
/// <param name="Diff">Dry run: diff from the current text to the backup.</param>
public sealed record PlcRestorePartResult(string TreePath, string Aspect, string State, string? Detail = null, string? Diff = null);

/// <summary>The verification step of edit_plc_object.</summary>
/// <param name="Mode">"none", "check" or "build".</param>
/// <param name="Ran">The check or build ran (it does not run after a failed write).</param>
/// <param name="Passed">No new error belongs to the object. Null when it did not run, or when the messages could not tell (see Note).</param>
/// <param name="CompilerVerdict">check: CheckAllObjects' answer. build: the build succeeded.</param>
/// <param name="Baseline">What the new errors are compared with: "a check before the write".</param>
/// <param name="NewErrors">Errors the check or build added that belong to the object (its file, or its name in the message).</param>
/// <param name="OtherNewErrors">Errors the check or build added elsewhere (callers, other objects).</param>
/// <param name="Saved">The verification saved the project (a build saves first).</param>
/// <param name="Problems">Parts of the IDE's messages that could not be read.</param>
/// <param name="PossiblyPreExistingErrors">Errors of the object that may be old, because the check before the write did not show all its messages in time. They do not start a rollback.</param>
public sealed record PlcEditVerification(string Mode, bool Ran, bool? Passed, bool? CompilerVerdict, string? Baseline,
    IReadOnlyList<PlcIdeMessage> NewErrors, IReadOnlyList<PlcIdeMessage> OtherNewErrors, bool Saved, string? Note = null,
    IReadOnlyList<string>? Problems = null, IReadOnlyList<PlcIdeMessage>? PossiblyPreExistingErrors = null);

/// <summary>Outcome of edit_plc_object.</summary>
/// <param name="Applied">Something of the object changed and is still changed (false after a complete rollback).</param>
/// <param name="Succeeded">Every requested part was written and verified, and the verification found no new error of the object.</param>
/// <param name="Declaration">The declaration write (dry run: its preview). Null when no declaration was given.</param>
/// <param name="Implementation">The implementation write (dry run: its preview). Null when no implementation was given, or not attempted after a failed declaration write.</param>
/// <param name="DeclarationHash">The declaration's hash read back at the end (after a rollback: the restored one).</param>
/// <param name="ImplementationHash">The implementation's hash read back at the end.</param>
/// <param name="BackupPath">One backup of the object and all its parts, taken before the first write.</param>
/// <param name="RolledBack">A rollback ran.</param>
/// <param name="Rollback">Per part: "Restored", "NotWritten" (the edit did not write it; left as it is), "NotRestored" or "Unknown".</param>
/// <param name="ObjectBlocked">A part could not be restored: further writes to the object are refused in this session until restore_plc_object_backup or a fresh read_plc_object_code.</param>
/// <param name="Persistence">What reached the disk, and what a rollback could not undo.</param>
/// <param name="Save">save=true: the result of saving the project.</param>
public sealed record PlcEditResult(bool Applied, bool Succeeded, bool DryRun, string TreePath, string SafetyReason, string? Error,
    PlcCodeWriteResult? Declaration = null, PlcCodeWriteResult? Implementation = null,
    string? DeclarationHash = null, string? ImplementationHash = null, string? BackupPath = null,
    PlcEditVerification? Verification = null, bool RolledBack = false, IReadOnlyList<PlcRestorePartResult>? Rollback = null,
    bool ObjectBlocked = false, string? Persistence = null, AutomationOperationResult? Save = null,
    bool Conflict = false, string? CurrentHash = null, bool Blocked = false, string? BlockingDialog = null,
    IReadOnlyList<string>? Warnings = null, IReadOnlyList<string>? Notes = null, IReadOnlyList<string>? Unchecked = null);

/// <summary>Outcome of restore_plc_object_backup.</summary>
/// <param name="Route">"bodies" (the object exists: its texts are written back), "native-import" (a deleted object is imported from its native file) or "refused".</param>
/// <param name="PreRestoreBackupPath">The backup of the current state taken before the restore wrote anything.</param>
/// <param name="GuidRestored">After a native import: the object has the GUID it had.</param>
public sealed record PlcRestoreResult(bool Applied, bool Succeeded, bool DryRun, string BackupPath, string? TreePath, string Route, string? Error,
    string SafetyReason, IReadOnlyList<PlcRestorePartResult> Parts, string? PreRestoreBackupPath = null, bool? GuidRestored = null,
    IReadOnlyList<string>? Warnings = null);
