using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>Options for <see cref="XaeShellSession.WritePlcObjectCodeAsync(string, bool, Func{string, string}, PlcCodeWriteOptions, string, CancellationToken)"/>.</summary>
/// <param name="DryRun">Run every check and return the current text without writing.</param>
/// <param name="AllowInputMismatch">Write an FBD/LD body although a box gets fewer InputFlags entries than inputs (reported as a warning).</param>
/// <param name="AllowRemoval">The removal count the caller expects (from a dry run); a graphical write that removes networks, boxes, operands, inputs, CFC elements or connections is refused unless this equals the count.</param>
/// <param name="Scope">Read after the new text is made: the network a network operation named, so old and new networks are matched by the operation.</param>
public sealed record PlcCodeWriteOptions(bool DryRun = false, bool AllowInputMismatch = false, int? AllowRemoval = null, Func<GraphicalEditScope?>? Scope = null)
{
    /// <summary>The hash the caller read (BodyHash or the text hash). A different current hash is a conflict: nothing is written.</summary>
    public string? ExpectedHash { get; init; }

    /// <summary>A further check on the current text (a network operation's network Id and hash); a conflict stops the write.</summary>
    public Func<string, PlcWriteConflict?>? Precondition { get; init; }

    /// <summary>
    /// The removals an operation confirmed itself (an SFC operation with confirmRemovals), read after the new text was
    /// made; used when <see cref="AllowRemoval"/> is not given.
    /// </summary>
    public Func<int?>? ConfirmedRemovals { get; init; }

    /// <summary>On a read-back mismatch, write the text from before back (opt-in; the default reports both diffs and the backup).</summary>
    public bool RestoreOnMismatch { get; init; }

    /// <summary>A restore from a backup: the exact backup text is written (no format guard, no auto-repair) and an unbound item is written with the bare setter.</summary>
    internal bool Restore { get; init; }

    /// <summary>The caller took the backup already (a restore backs up the whole object once).</summary>
    internal bool SkipBackup { get; init; }

    /// <summary>The declaration the CFC checks use instead of the stored one: the new declaration of an edit_plc_object, checked before it is written.</summary>
    internal string? DeclarationForChecks { get; init; }
}

/// <summary>XAE shows a modal dialog while a PLC call waits. The server never answers it.</summary>
public sealed class XaeDialogBlockedException(int processId, IReadOnlyList<Hmi.HmiIdeDialog> dialogs, string what)
    : InvalidOperationException(
        $"XAE (process {processId}) shows a dialog during {what}: {string.Join("; ", dialogs)}. The server never answers IDE dialogs; " +
        "answer it in XAE. The call is still waiting there and other XAE tools queue behind it. Whether the change was applied is unknown: " +
        "read the object back afterwards.")
{
    public int ProcessId { get; } = processId;
    public IReadOnlyList<Hmi.HmiIdeDialog> Dialogs { get; } = dialogs;

    /// <summary>The title of the first dialog.</summary>
    public string Title => Dialogs.Count > 0 ? Dialogs[0].Title : "";
}

/// <summary>
/// Creating PLC objects and writing their code, with the checks that keep a write from being lost without notice.
///
/// Why this is more than a property set. On TwinCAT 3.1.4024, setting ITcPlcImplementation.ImplementationText to
/// ST only changes the IDE's memory: a hidden, unsaved document appears for the member and the .TcPOU stays as it
/// was. Setting a graphical (NWL/SFC/CFC) body on ANY object stored in the same .TcPOU then closes every document
/// of that file without saving, reloads the POU from disk and writes the file: all unsaved ST text in that file
/// silently reverts to the disk state (a freshly created action goes back to empty) while every call reports
/// success. On 3.1.4026 an ST write reaches the file at once unless the POU's document is open and dirty; then a
/// following graphical write drops a new member completely (32-bit shell) or raises a modal "Save File As"
/// (64-bit shell). Closing the solution without saving loses the pending text the same way.
///
/// So every write here (1) saves the documents of the object's own file before and after setting the text, which
/// removes the pending state the loss depends on, (2) reads the text back through a NEW tree lookup (the item
/// used for a graphical write is dead afterwards) and compares it with what was written, (3) checks the file on
/// disk, and (4) for a graphical write snapshots every other member of the file first, compares afterwards and
/// puts back what changed. Written objects are remembered so that save and build can report later losses.
/// </summary>
public sealed partial class XaeShellSession
{
    private readonly WrittenObjectTracker _written = new();

    /// <summary>Tree item types stored inside their parent's file: actions, methods, properties, accessors, transitions.</summary>
    private static readonly HashSet<int> MemberItemTypes =
    [
        PlcObjectKinds.Action, PlcObjectKinds.Method, PlcObjectKinds.InterfaceMethod, PlcObjectKinds.Property, PlcObjectKinds.InterfaceProperty,
        PlcObjectKinds.PropertyGet, PlcObjectKinds.PropertySet, PlcObjectKinds.Transition, PlcObjectKinds.InterfacePropertyGet, PlcObjectKinds.InterfacePropertySet,
    ];

    /// <summary>Where an object lives on disk: its file, the element names leading to it, and the object that owns the file.</summary>
    private sealed record PlcFileLocation(string FilePath, IReadOnlyList<string> Names, object Owner, string OwnerTreePath);

    private sealed record MemberSnapshot(string TreePath, IReadOnlyList<string> Names, string? Declaration, string? Implementation);

    // ---- create -------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates a PLC object with ITcSmTreeItem.CreateChild: one call both writes the file and registers it with
    /// the IDE (GUID and .xti in sync), which is why objects are never created by writing template files. The
    /// kind and its vInfo come from <see cref="PlcObjectKinds"/>; a property's Get/Set are separate calls,
    /// because TwinCAT creates a property without them.
    ///
    /// After creation the documents of the object's file are saved (with the POU open and dirty in the editor,
    /// 3.1.4026 only marks that document dirty and the new member is not in the file yet), the object is looked
    /// up again, and its Id is read from the file: the tree item's ProduceXml carries no Id for any kind.
    /// </summary>
    public Task<PlcObjectCreationResult> CreatePlcObjectAsync(
        string parentTreePath, string name, string kind, PlcObjectCreateOptions options, string safetyReason, CancellationToken ct) =>
        RunWatchingDialogsAsync(() =>
        {
            string? newTreePath = null;
            var children = new List<string>();
            try
            {
                var sysManager = GetOrCreateSysManager();
                var parent = ComInvoke(sysManager, "LookupTreeItem", parentTreePath)!;
                var parentType = TryGetInt(() => Convert.ToInt32(ComGet(parent, "ItemType")));
                var subType = PlcObjectKinds.Resolve(kind, options.PouType, parentType);
                var calls = PlcObjectKinds.Plan(subType, name, options);

                var child = ComInvoke(parent, "CreateChild", calls[0].Name, calls[0].SubType, "", calls[0].VInfo)!;
                newTreePath = TryGetString(() => (string)ComGet(child, "PathName")!) ?? $"{parentTreePath}^{name}";

                foreach (var accessor in calls.Skip(1))
                {
                    var created = ComInvoke(child, "CreateChild", accessor.Name, accessor.SubType, "", accessor.VInfo)!;
                    children.Add(TryGetString(() => (string)ComGet(created, "PathName")!) ?? $"{newTreePath}^{accessor.Name}");
                }

                var warnings = new List<string>();
                // The object must resolve through a new lookup before it is reported as created.
                object fresh;
                try { fresh = ComInvoke(sysManager, "LookupTreeItem", newTreePath)!; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new PlcObjectCreationResult(Applied: true, Succeeded: false, newTreePath, Guid: null, safetyReason,
                        $"CreateChild returned, but '{newTreePath}' cannot be looked up afterwards ({UnwrapComMessage(ex)}). Check the project tree before continuing.",
                        Kind: PlcObjectKinds.Describe(subType), Children: children.Count > 0 ? children : null);
                }

                string? guid = null;
                string? file = null;
                if (TryLocate(fresh) is { } location)
                {
                    file = location.FilePath;
                    var unsaved = SaveDocumentsOf(location.FilePath);
                    guid = PlcObjectFile.Find(location.FilePath, location.Names)?.Id;
                    if (guid is null)
                        warnings.Add(unsaved.Count > 0
                            ? $"The object is not in '{location.FilePath}' yet: {string.Join(", ", unsaved)} has unsaved changes that could not be saved. Save it in XAE (or save_project) before writing a graphical body in this POU."
                            : $"The object's element was not found in '{location.FilePath}', so no Id can be reported yet. Run save_project.");
                }

                NoteTreeChange($"created {newTreePath}");
                return new PlcObjectCreationResult(Applied: true, Succeeded: true, newTreePath, guid, safetyReason, Error: null,
                    Kind: PlcObjectKinds.Describe(subType), Children: children.Count > 0 ? children : null, File: file,
                    Warnings: warnings.Count > 0 ? warnings : null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A property may exist while one of its accessors failed: report what was made so it can be fixed or deleted.
                return new PlcObjectCreationResult(Applied: newTreePath is not null, Succeeded: false, newTreePath, Guid: null, safetyReason,
                    UnwrapComMessage(ex), Children: children.Count > 0 ? children : null);
            }
        }, $"creating '{parentTreePath}^{name}'", ct);

    // ---- write --------------------------------------------------------------------------------------------

    public Task<PlcCodeWriteResult> WritePlcObjectCodeAsync(
        string treePath, bool implementation, string newText, bool dryRun, string safetyReason, CancellationToken ct) =>
        WritePlcObjectCodeAsync(treePath, implementation, _ => newText, new PlcCodeWriteOptions(DryRun: dryRun), safetyReason, ct);

    /// <summary>
    /// Writes the declaration or implementation of a PLC object and verifies it (see the class remarks).
    /// <paramref name="newTextFrom"/> gets the current text and returns the new one, so a read-modify-write (a
    /// single network of a diagram) happens in one step on the IDE thread; an ArgumentException or
    /// FormatException it throws is returned as the refusal reason.
    /// </summary>
    public async Task<PlcCodeWriteResult> WritePlcObjectCodeAsync(
        string treePath, bool implementation, Func<string, string> newTextFrom, PlcCodeWriteOptions options, string safetyReason, CancellationToken ct)
    {
        try
        {
            return await RunWatchingDialogsAsync(() => WriteCore(treePath, implementation, newTextFrom, options, safetyReason),
                $"the write to '{treePath}'", ct);
        }
        catch (XaeDialogBlockedException blocked)
        {
            // The IDE thread is still inside the call, waiting for the dialog: the state is unknown until it is answered.
            var setterCalled = !options.DryRun && _pendingSetterCalled;
            return new PlcCodeWriteResult(Applied: setterCalled, Succeeded: false, treePath, PreviousText: null, safetyReason, blocked.Message,
                StoredState: setterCalled ? "unknown" : null, Blocked: true, BlockingDialog: blocked.Title, MayHaveApplied: setterCalled,
                BackupPath: options.DryRun ? null : _pendingBackupPath);
        }
    }

    /// <summary>The write protocol, on the IDE thread: one writer per solution across server processes, then <see cref="WriteLocked"/>.</summary>
    private PlcCodeWriteResult WriteCore(string treePath, bool implementation, Func<string, string> newTextFrom, PlcCodeWriteOptions options, string safetyReason)
    {
        _pendingSetterCalled = false;
        _pendingBackupPath = null;
        var warnings = new List<string>();
        IDisposable? writeLock = null;
        if (!options.DryRun)
        {
            writeLock = AcquireWriteLock(warnings, out var busy);
            if (busy is not null)
                return new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, safetyReason, busy, Warnings: warnings.Count > 0 ? warnings : null);
        }
        try
        {
            return WriteLocked(treePath, implementation, newTextFrom, options, safetyReason, warnings);
        }
        finally
        {
            writeLock?.Dispose();
        }
    }

    private PlcCodeWriteResult WriteLocked(string treePath, bool implementation, Func<string, string> newTextFrom, PlcCodeWriteOptions options, string safetyReason,
        List<string> warnings)
    {
        var aspect = implementation ? "implementation" : "declaration";
        var label = $"{treePath.Split('^')[^1]}/{aspect}";
        string? previous = null;
        string? requested = null; // the text asked for, once it is known
        var attempted = false;  // the setter was called: XAE may have reloaded the file even if it threw
        var set = false;        // the setter returned
        object? sysManager = null;
        PlcFileLocation? location = null;
        List<MemberSnapshot>? snapshot = null;
        var restored = false;
        IReadOnlyList<string>? repairs = null;
        IReadOnlyList<string>? removals = null;
        int? removalCount = null;
        string? sha256Before = null;
        string? backupPath = null;
        PlcWritePreview? preview = null;
        IReadOnlyList<string>? openEditors = null;

        PlcCodeWriteResult Refuse(string error) =>
            new(Applied: false, Succeeded: false, treePath, PreviousText: null, safetyReason, error, Warnings: warnings.Count > 0 ? warnings : null,
                Repairs: repairs, Removals: removals, RemovalCount: removalCount, Sha256Before: sha256Before, BackupPath: backupPath);

        if (!options.DryRun && !options.Restore && BlockedReason(treePath) is { } blockedBy)
            return Refuse(blockedBy);

        try
        {
            sysManager = GetOrCreateSysManager();
            var item = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
            previous = ReadAspect(item, implementation);
            if (previous is null)
                return Refuse(MissingPlcAspect(treePath, implementation ? "implementation (GVLs/DUTs/folders have no executable body)" : "declaration"));
            sha256Before = PlcWriteProtocol.Hash(previous);

            // ---- precondition: the caller edits the version it read ----
            if ((PlcWriteProtocol.CheckExpected(previous, options.ExpectedHash, $"{aspect} of '{treePath}'") ?? options.Precondition?.Invoke(previous)) is { } conflict)
                return new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, safetyReason, conflict.Message,
                    Warnings: warnings.Count > 0 ? warnings : null, Conflict: true, CurrentHash: conflict.CurrentHash, CurrentView: conflict.CurrentView,
                    Sha256Before: sha256Before);

            string newText;
            try { newText = newTextFrom(previous) ?? throw new ArgumentException("No text was given."); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or System.Xml.XmlException)
            {
                return Refuse($"{ex.Message} Nothing was written.");
            }

            requested = newText;
            var textToSet = newText;
            var graphical = false;
            if (implementation)
            {
                // A graphical body (FBD/LD networks, SFC, CFC) comes back as XML. It may be replaced by XML in the
                // same storage format (read with includeGraphicalXml, edit, write back; FBD and LD are both NWL),
                // but never by ST text or another format, which would throw away the diagram.
                var currentFormat = StorageFormat(previous);
                var newFormat = StorageFormat(newText);
                if (currentFormat is not null && GraphicalBody.StorageFormats.Contains(currentFormat) && GraphicalBody.LooksLikeXml(newText))
                {
                    // Parsed, not matched by text: a body that is not XML and one with another root get different answers.
                    try { GraphicalBody.Parse(newText, expectedRoot: currentFormat); }
                    catch (GraphicalBodyException ex) when (ex.Error == GraphicalBodyError.NotXml)
                    {
                        return Refuse($"The new {currentFormat} body for '{treePath}' is not well-formed XML ({ex.InnerException?.Message ?? ex.Message}); nothing was written.");
                    }
                    catch (GraphicalBodyException ex)
                    {
                        return Refuse($"The new body for '{treePath}' has the wrong root element. {ex.Message} Nothing was written.");
                    }
                }
                if (currentFormat != newFormat)
                    return Refuse(currentFormat is not null
                        ? $"'{treePath}' is implemented in {GraphicalLanguage(previous)}; its body can only be replaced with {currentFormat} XML " +
                          "as returned by ReadPlcObjectCode with includeGraphicalXml=true (edit that XML), or with PLCopen XML via ImportPlcObject. Nothing was written."
                        : $"'{treePath}' is implemented in ST; it cannot be given a {GraphicalLanguage(newText)} XML body. Nothing was written.");
                if (newFormat is not null)
                {
                    graphical = true;
                    try { GraphicalXml.Parse(newText); }
                    catch (System.Xml.XmlException ex)
                    {
                        return Refuse($"The new {newFormat} body is not well-formed XML ({ex.Message}); nothing was written.");
                    }

                    // Rules of the format (FBD/LD and CFC), checked on the stored and the new body: only what this
                    // write introduces is refused, so an unrelated edit of a body with a known oddity is possible.
                    // SFC: SfcValidator checks the chart and refuses structural changes no probe has shown XAE to build
                    // (SfcValidator.UnprovenChanges); SfcWriteRule can switch back to attribute values only.
                    // The server repairs what it can derive in the inserted or changed parts, and refuses a body
                    // that lost networks, boxes, operands, inputs, CFC elements or connections unless the caller
                    // passed the removal count.
                    // A restore writes the backup's text exactly as the IDE held it: no rules, no repairs, no removal guard.
                    if (!options.Restore)
                    {
                        var declaration = newFormat == "CFC" ? options.DeclarationForChecks ?? ReadAspect(item, implementation: false) : null;
                        // FBD/LD rules that depend on the TwinCAT build (docs/GRAPHICAL_PROBES.md, section 14) get the build XAE uses.
                        var build = newFormat == "NWL" ? TwinCatBuilds.Parse(TwinCatBuild(pinnedOnly: true)) : null;
                        var guard = GraphicalWriteGuard.Check(previous, newText, options.Scope?.Invoke(), options.AllowRemoval ?? options.ConfirmedRemovals?.Invoke(), options.AllowInputMismatch, declaration, build);
                        warnings.AddRange(guard.Warnings);
                        repairs = guard.Repairs.Count > 0 ? guard.Repairs : null;
                        removals = guard.Removals.Count > 0 ? guard.Removals : null;
                        removalCount = guard.RemovalCount > 0 ? guard.RemovalCount : null;
                        if (guard.Refusal is not null)
                            return Refuse(guard.Refusal + " Nothing was written.");
                        newText = guard.Body;
                    }
                    requested = newText;
                    textToSet = GraphicalXml.PrepareForWrite(newText);
                }
            }

            // ---- dry run: what the write would change, never the raw XML ----
            preview = PlcWriteProtocol.Preview(previous, newText, label);
            if (options.DryRun)
                return new PlcCodeWriteResult(Applied: false, Succeeded: true, treePath,
                    graphical || previous.Length > PlcWriteProtocol.InlineTextLimit ? null : previous, safetyReason, Error: null,
                    StoredLength: previous.Length, Warnings: warnings.Count > 0 ? warnings : null, Repairs: repairs, Removals: removals, RemovalCount: removalCount,
                    Sha256Before: preview.Sha256Before, Sha256After: preview.Sha256After, Changed: preview.Changed, Diff: preview.Diff, Counts: preview.Counts,
                    XmlChangedOutsideView: graphical ? preview.XmlChangedOutsideView : null, ChangedOutsideView: preview.ChangedOutsideView);

            // ---- never while logged in: a code change would become an online change ----
            switch (PlcLoginState())
            {
                case true:
                    return Refuse("The PLC project is logged in (XAE is in online mode). A code write now would be an online change. Log out in XAE, then retry. Nothing was written.");
                case null:
                    warnings.Add("Whether XAE is logged in to the PLC could not be read; the write went ahead.");
                    break;
            }

            // ---- before the write: nothing of this file may be pending in the IDE only ----
            location = TryLocate(item);
            if (location is null)
            {
                // Without the file nothing below can protect the text: this is the unverified write that lost code.
                // A restore is the exception: a body that broke the item's binding (a wrong TypeList GUID) leaves it
                // without a file, and only the bare setter brings it back (measured in the probes).
                if (graphical && !options.Restore)
                    return Refuse($"The file that stores '{treePath}' could not be determined, so its documents cannot be saved and the other members of its POU cannot be " +
                                  "protected while XAE reloads the file for a graphical write. Run save_project and retry. Nothing was written.");
                warnings.Add(graphical
                    ? $"The file that stores '{treePath}' could not be determined (the item is unbound). The backup's body was written with the bare setter; " +
                      "the other members of the POU were not snapshotted. Run save_project and read the object back."
                    : $"The file that stores '{treePath}' could not be determined: its documents were not saved and the file was not checked (OnDisk is null). " +
                      "The text is in the IDE only as far as this tool can tell; run save_project and read the object back before a graphical write in the same POU, a build or a close.");
            }
            else
            {
                openEditors = OpenEditorsOf(location.FilePath);
                if (openEditors.Count > 0)
                    warnings.Add($"Open in XAE: {string.Join(", ", openEditors)}. On TwinCAT 3.1.4026 a graphical write closes the editors of the POU's file (measured); " +
                                 "their unsaved text is saved before the write.");
            }

            // ---- durable backup of the object and its children, read from the IDE ----
            if (!options.SkipBackup)
            {
                try
                {
                    backupPath = TakeBackup(item, treePath, "write", aspect, sha256Before, location, forDelete: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return Refuse($"The backup before the write could not be written ({ex.Message}). Nothing was written.");
                }
                _pendingBackupPath = backupPath;
            }

            if (location is not null)
            {
                var unsaved = SaveDocumentsOf(location.FilePath);
                if (graphical)
                {
                    if (unsaved.Count > 0)
                        return Refuse($"'{Path.GetFileName(location.FilePath)}' has unsaved changes in XAE that could not be saved ({string.Join(", ", unsaved)}). " +
                                      "A graphical write reloads that file from disk and would discard them (or raise a Save As dialog). Save or close it in XAE, then retry. Nothing was written.");

                    snapshot = SnapshotMembers(location);
                    var pending = MembersNotOnDisk(location.FilePath, snapshot, treePath, implementation);
                    if (pending.Count > 0)
                    {
                        NudgeOwnerSave(location);
                        pending = MembersNotOnDisk(location.FilePath, snapshot, treePath, implementation);
                    }
                    if (pending.Where(p => p.Missing).Select(p => p.TreePath).ToList() is { Count: > 0 } missing)
                        return Refuse($"{string.Join(", ", missing)} exist{(missing.Count == 1 ? "s" : "")} in the IDE but not in '{location.FilePath}'. " +
                                      "A graphical write reloads the file from disk and would remove them. Run save_project and retry. Nothing was written.");
                    // Text that could not be brought to disk is still safe: it is in the snapshot and put back below.
                }
            }

            // ---- set, save the file's documents, read back through a new lookup ----
            var attempts = 0;
            string stored;
            PlcTextCheck check;
            while (true)
            {
                attempts++;
                attempted = true;
                _pendingSetterCalled = true;
                WriteAspectWatched(item, implementation, textToSet, $"the write to '{treePath}'");
                set = true;
                if (location is not null)
                    SaveDocumentsOf(location.FilePath);
                item = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
                stored = ReadAspect(item, implementation) ?? "";
                check = PlcCodeComparison.Check(newText, stored, previous);
                // Only "did not land" is worth a second set; a different text would just be written the same way again.
                if (check.Matches || attempts >= 2 || check.State is not ("empty" or "unchanged"))
                    break;
            }
            if (attempts > 1)
                warnings.Add(check.Matches
                    ? "The first read-back showed that the text had not landed; a second write did. Check the object once more before relying on it."
                    : "The text was set twice; the read-back did not match either time.");

            // The model comparison ignores field order, list typing, line ends in values and TypeList order. Say
            // when the stored text differs in those, so nothing the comparison hides goes unreported.
            if (graphical && check.Matches && GraphicalBody.StrictDifferences(newText, stored, max: 6) is { Count: > 0 } strict)
                warnings.Add("The stored body is the same model as written, but its text differs beyond layout whitespace: " +
                             string.Join(" | ", strict.Take(5)) + (strict.Count > 5 ? " (and more)" : ""));

            // ---- a graphical write reloads the file: every other member must still be what it was ----
            var lost = new List<string>();
            if (snapshot is not null)
            {
                restored = true;
                RestoreMembers(sysManager, location!, snapshot, treePath, implementation, warnings, lost);
            }

            // ---- the file ----
            bool? onDisk = null;
            if (location is not null && check.Matches)
            {
                onDisk = DiskHolds(location.FilePath, location.Names, implementation, newText);
                if (onDisk == false)
                {
                    NudgeOwnerSave(location);
                    onDisk = DiskHolds(location.FilePath, location.Names, implementation, newText);
                }
                if (onDisk == false)
                    warnings.Add($"The text is in the IDE but not in '{location.FilePath}' yet. Run save_project and read its report before the file is committed, built elsewhere or downloaded.");
            }

            // Recorded also when the read-back does not match: save and build then keep reporting the object
            // until it holds the text, or until a save has reported what it holds instead.
            _written.Record(treePath, implementation, newText, location?.FilePath, location?.Names, previous);

            var applied = check.Matches || !PlcCodeComparison.Same(stored, previous);
            var sha256After = PlcWriteProtocol.Hash(stored);
            string? error = null;
            string? intendedDiff = null, storedDiff = null, restoreState = null;
            if (!check.Matches)
            {
                error = $"The {aspect} of '{treePath}' was set without an error, but reading it back shows that {check.Detail}. " +
                        (check.State is "empty" or "unchanged" ? "The write did not take effect. " : "The object does not hold what was written. ") +
                        (backupPath is not null ? $"The text from before is in the backup '{backupPath}'. " : "") +
                        "Read the object, then write again.";
                // Both diffs: what was asked for (from the text before) and what is stored instead (from what was asked for).
                intendedDiff = preview?.Diff;
                storedDiff = PlcWriteProtocol.Preview(newText, stored, label).Diff;
                if (options.RestoreOnMismatch && applied)
                {
                    (restoreState, var restoredHash) = RestorePreviousText(sysManager, treePath, implementation, previous, location, warnings);
                    if (restoredHash is not null)
                        sha256After = restoredHash;
                    error += restoreState == "Restored"
                        ? " restoreOnMismatch: the text from before was written back and read back."
                        : $" restoreOnMismatch: writing the text from before back did not succeed ({restoreState}); the backup holds it.";
                    if (restoreState == "Restored")
                        applied = false;
                }
            }
            if (lost.Count > 0)
                error = (error is null ? "" : error + " ") +
                        $"The write changed other members of '{Path.GetFileName(location!.FilePath)}' and they could not be put back: {string.Join(" | ", lost)}";

            if (backupPath is not null)
                BackupStore.Complete(backupPath, sha256After, check.Matches ? lost.Count == 0 ? "verified" : "verified, other members changed" : restoreState == "Restored" ? "mismatch, restored" : "mismatch");

            return new PlcCodeWriteResult(applied, Succeeded: error is null, treePath, previous.Length <= PlcWriteProtocol.InlineTextLimit ? previous : null, safetyReason, error,
                Verified: check.Matches, StoredState: check.State, StoredLength: check.StoredLength, OnDisk: onDisk, File: location?.FilePath,
                Attempts: attempts, Warnings: warnings.Count > 0 ? warnings : null, Repairs: repairs, Removals: removals, RemovalCount: removalCount,
                Sha256Before: sha256Before, Sha256After: sha256After, Diff: intendedDiff, StoredDiff: storedDiff, BackupPath: backupPath,
                RestoreState: restoreState, OpenEditors: openEditors is { Count: > 0 } ? openEditors : null);
        }
        catch (XaeDialogBlockedException blocked)
        {
            // A dialog stopped the setter or the read-back: never retried, never answered. Reading back would wait for it too.
            if (backupPath is not null)
                BackupStore.Complete(backupPath, null, "blocked by a dialog");
            if (attempted && requested is not null)
                _written.Record(treePath, implementation, requested, location?.FilePath, location?.Names, previous);
            return new PlcCodeWriteResult(Applied: attempted, Succeeded: false, treePath, PreviousText: null, safetyReason, blocked.Message,
                StoredState: attempted ? "unknown" : null, File: location?.FilePath, Warnings: warnings.Count > 0 ? warnings : null,
                Sha256Before: sha256Before, BackupPath: backupPath, Blocked: true, BlockingDialog: blocked.Title, MayHaveApplied: attempted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!attempted)
                return new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, safetyReason, UnwrapComMessage(ex),
                    Warnings: warnings.Count > 0 ? warnings : null, Sha256Before: sha256Before, BackupPath: backupPath);

            // The setter was called. Whether it returned or threw, the object and its file may have changed (a
            // graphical set reloads the POU file before it can fail). Read it back: Applied is false only when the
            // object holds the text from before; the backup holds that text in every case. The other members are
            // still compared with the snapshot and put back.
            string? after = null;
            try
            {
                if (sysManager is not null)
                    after = ReadAspectWatched(ComInvoke(sysManager, "LookupTreeItem", treePath)!, implementation, $"the read-back of '{treePath}'");
            }
            catch (Exception readEx) when (readEx is not OperationCanceledException)
            {
                _logger.LogDebug(readEx, "Reading '{TreePath}' back after a failed write failed too.", treePath);
            }
            var afterHash = after is null ? null : PlcWriteProtocol.Hash(after);
            var unchanged = afterHash is not null && afterHash == sha256Before;
            var landed = after is not null && requested is not null && PlcCodeComparison.Same(requested, after);
            var state = after is null ? "unknown" : unchanged ? "unchanged" : landed ? "match" : "different";
            var error = (set
                ? $"The {aspect} was set, but verifying it failed: {UnwrapComMessage(ex)}"
                : $"Setting the {aspect} failed: {UnwrapComMessage(ex)}") +
                (state switch
                {
                    "unchanged" => " Reading it back shows the text from before: nothing was applied.",
                    "match" => " Reading it back shows the new text.",
                    "different" => " Reading it back shows other text than before and than was asked for.",
                    _ => $" It could not be read back; the state of '{treePath}' is unknown. Read it before continuing.",
                }) +
                (backupPath is not null ? $" The text from before is in the backup '{backupPath}'." : "");
            if (snapshot is not null && !restored && sysManager is not null && location is not null)
            {
                var lost = new List<string>();
                try { RestoreMembers(sysManager, location, snapshot, treePath, implementation, warnings, lost); }
                catch (Exception restoreEx) when (restoreEx is not OperationCanceledException)
                {
                    lost.Add($"the other members of the file could not be checked ({UnwrapComMessage(restoreEx)})");
                }
                if (lost.Count > 0)
                    error += $" Other members of '{Path.GetFileName(location.FilePath)}' changed and could not be put back: {string.Join(" | ", lost)}";
            }
            // The next save or build compares the object with what was asked for.
            if (requested is not null && !unchanged)
                _written.Record(treePath, implementation, requested, location?.FilePath, location?.Names, previous);
            if (backupPath is not null)
                BackupStore.Complete(backupPath, afterHash, $"setter failed; read back: {state}");
            return new PlcCodeWriteResult(Applied: !unchanged, Succeeded: false, treePath,
                PreviousText: previous is { Length: <= PlcWriteProtocol.InlineTextLimit } ? previous : null, safetyReason, error,
                StoredState: state, File: location?.FilePath, Warnings: warnings.Count > 0 ? warnings : null,
                Sha256Before: sha256Before, Sha256After: afterHash, BackupPath: backupPath, MayHaveApplied: after is null);
        }
    }

    /// <summary>
    /// restoreOnMismatch: writes the text from before back after a read-back mismatch and reads it back. Returns
    /// "Restored", "NotRestored" or "Unknown" and the hash now held (null when unknown).
    /// </summary>
    private (string State, string? Hash) RestorePreviousText(object sysManager, string treePath, bool implementation, string previous,
        PlcFileLocation? location, List<string> warnings)
    {
        try
        {
            var item = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
            var text = GraphicalCodeRenderer.RootTag(previous) is not null ? GraphicalXml.PrepareForWrite(previous) : previous;
            WriteAspectWatched(item, implementation, text, $"the restore of '{treePath}'");
            if (location is not null)
                SaveDocumentsOf(location.FilePath);
            var now = ReadAspectWatched(ComInvoke(sysManager, "LookupTreeItem", treePath)!, implementation, $"the read-back of '{treePath}'") ?? "";
            var restoredOk = PlcCodeComparison.Same(previous, now);
            if (restoredOk)
                _written.Record(treePath, implementation, previous, location?.FilePath, location?.Names);
            return (restoredOk ? "Restored" : "NotRestored", PlcWriteProtocol.Hash(now));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Writing the text from before back failed: {UnwrapComMessage(ex)}");
            return ("Unknown", null);
        }
    }

    private static string? ReadAspect(object item, bool implementation)
        => implementation
            ? item is ITcPlcImplementation impl ? RetryIfComBusy(() => impl.ImplementationText) ?? "" : null
            : item is ITcPlcDeclaration decl ? RetryIfComBusy(() => decl.DeclarationText) ?? "" : null;

    private static void WriteAspect(object item, bool implementation, string text)
    {
        if (implementation)
            RetryIfComBusy(() => ((ITcPlcImplementation)item).ImplementationText = text);
        else
            RetryIfComBusy(() => ((ITcPlcDeclaration)item).DeclarationText = text);
    }

    // ---- file location, documents, snapshots ------------------------------------------------------------------

    /// <summary>
    /// The file that stores a tree item (the FullPath property in its ProduceXml) and the element names leading
    /// to it inside that file. Null for items without a file (folders) or when the IDE does not report one.
    /// </summary>
    private PlcFileLocation? TryLocate(object item)
    {
        try
        {
            var xml = (string)ComInvoke(item, "ProduceXml", false)!;
            var path = XDocument.Parse(xml).Descendants("VSProperty")
                .FirstOrDefault(p => (string?)p.Element("Name") == "FullPath")?.Element("Value")?.Value;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                return null;

            // The item and its parents up to the object that owns the file (the first one that is neither a
            // member nor a folder inside a POU).
            var items = new List<object> { item };
            var chain = new List<(string Name, int ItemType)> { ((string)ComGet(item, "Name")!, TryGetInt(() => Convert.ToInt32(ComGet(item, "ItemType")))) };
            while (items.Count < 12 && (MemberItemTypes.Contains(chain[^1].ItemType) || (items.Count > 1 && chain[^1].ItemType == PlcObjectKinds.Folder)))
            {
                var parent = ComGet(items[^1], "Parent")!;
                items.Add(parent);
                chain.Add(((string)ComGet(parent, "Name")!, TryGetInt(() => Convert.ToInt32(ComGet(parent, "ItemType")))));
            }
            var (names, ownerIndex) = FileElementNames(chain);
            var owner = items[ownerIndex];
            return new PlcFileLocation(Path.GetFullPath(path), names, owner, (string)ComGet(owner, "PathName")!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not determine the file of a PLC tree item.");
            return null;
        }
    }

    /// <summary>
    /// The element names that lead to an object inside its file, from the tree: <paramref name="chain"/> is the
    /// item first, then its parents upward. A member (action, method, property, accessor, transition) is stored
    /// under the object it belongs to; a folder inside a POU is not a level in the file (a method in folder
    /// "Helpers" is a child of the POU element with FolderPath="Helpers\"), so folders between a member and its
    /// owner are skipped. Returns the names, owner first, and the index of the file's owner in the chain.
    /// </summary>
    internal static (IReadOnlyList<string> Names, int OwnerIndex) FileElementNames(IReadOnlyList<(string Name, int ItemType)> chain)
    {
        var names = new List<string> { chain[0].Name };
        var at = 0;
        while (MemberItemTypes.Contains(chain[at].ItemType))
        {
            var parent = at + 1;
            while (parent < chain.Count && chain[parent].ItemType == PlcObjectKinds.Folder)
                parent++;
            if (parent >= chain.Count)
                break;
            names.Insert(0, chain[parent].Name);
            at = parent;
        }
        return (names, at);
    }

    /// <summary>
    /// Saves the unsaved IDE documents of one PLC object file: the file's own editor document and the hidden
    /// per-member documents ("&lt;file&gt;;&lt;POU&gt;.&lt;member&gt;") an Automation Interface write opens. Only this file is
    /// saved, not the user's other unsaved work. Returns the documents that are still unsaved afterwards.
    /// </summary>
    private List<string> SaveDocumentsOf(string filePath)
    {
        var stillUnsaved = new List<string>();
        if (_dte is not { } dte)
            return stillUnsaved;
        try
        {
            var documents = RetryIfComBusy(() => dte.Documents);
            var count = (int)RetryIfComBusy(() => (int)documents.Count);
            for (var i = count; i >= 1; i--)
            {
                var index = i;
                dynamic document;
                string? name;
                try
                {
                    document = RetryIfComBusy(() => documents.Item(index));
                    name = TryGetString(() => (string)document.FullName);
                }
                catch (Exception ex) when (!IsComBusy(ex)) { continue; }
                if (string.IsNullOrEmpty(name) || !DocumentBelongsTo(name, filePath))
                    continue;
                if (RetryIfComBusy(() => (bool)document.Saved))
                    continue;

                // A read-only file would turn the save into a "Save As" prompt, which nobody may be there to answer.
                if (File.Exists(filePath) && File.GetAttributes(filePath).HasFlag(FileAttributes.ReadOnly))
                {
                    stillUnsaved.Add($"{DocumentLabel(name)} (the file is read-only)");
                    continue;
                }
                try { RetryIfComBusy(() => { document.Save(); }); }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
                {
                    _logger.LogDebug(ex, "Saving document '{Document}' failed.", name);
                }
                if (!TrySaved(document))
                    stillUnsaved.Add(DocumentLabel(name));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not go through the IDE's documents for '{File}'.", filePath);
        }
        return stillUnsaved;

        static bool TrySaved(dynamic document)
        {
            try { return (bool)document.Saved; }
            catch { return true; } // the document was closed by the save
        }
    }

    private static string DocumentLabel(string documentName)
    {
        var separator = documentName.IndexOf(';');
        return separator < 0 ? Path.GetFileName(documentName) : Path.GetFileName(documentName[..separator]) + documentName[separator..];
    }

    /// <summary>Whether an IDE document name is the file itself or one of its member documents ("file;POU.member").</summary>
    internal static bool DocumentBelongsTo(string documentName, string filePath)
    {
        var separator = documentName.IndexOf(';');
        var documentFile = separator < 0 ? documentName : documentName[..separator];
        try { return string.Equals(Path.GetFullPath(documentFile), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Every unsaved document of the IDE, by file name.</summary>
    private List<string> UnsavedDocuments()
    {
        var unsaved = new List<string>();
        if (_dte is not { } dte)
            return unsaved;
        try
        {
            var documents = RetryIfComBusy(() => dte.Documents);
            var count = (int)RetryIfComBusy(() => (int)documents.Count);
            for (var i = 1; i <= count; i++)
            {
                var index = i;
                try
                {
                    var document = RetryIfComBusy(() => documents.Item(index));
                    if (!(bool)document.Saved)
                        unsaved.Add(DocumentLabel((string)document.FullName));
                }
                catch (Exception ex) when (!IsComBusy(ex)) { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not list the IDE's documents.");
        }
        return unsaved;
    }

    /// <summary>Declaration and implementation of the file's owner and all its members, as the IDE holds them now.</summary>
    private List<MemberSnapshot> SnapshotMembers(PlcFileLocation location)
    {
        var result = new List<MemberSnapshot>();
        Walk(location.Owner, [location.Names[0]], depth: 0);
        return result;

        void Walk(object item, List<string> names, int depth)
        {
            var path = TryGetString(() => (string)ComGet(item, "PathName")!);
            if (path is null)
                return;
            result.Add(new MemberSnapshot(path, names, ReadAspect(item, implementation: false), ReadAspect(item, implementation: true)));
            if (depth < 3)
                Children(item, names, depth, folders: 0);
        }

        // Folders inside the POU hold members too; a folder is not a level in the file, so it adds no name.
        void Children(object item, List<string> names, int depth, int folders)
        {
            var count = TryGetInt(() => Convert.ToInt32(ComGet(item, "ChildCount")));
            for (var i = 1; i <= count; i++)
            {
                if (TryGetComChild(item, i) is not { } child)
                    continue;
                var type = TryGetInt(() => Convert.ToInt32(ComGet(child, "ItemType")));
                if (type == PlcObjectKinds.Folder && folders < 8)
                    Children(child, names, depth, folders + 1);
                else if (MemberItemTypes.Contains(type) && TryGetString(() => (string)ComGet(child, "Name")!) is { } name)
                    Walk(child, [.. names, name], depth + 1);
            }
        }
    }

    /// <summary>
    /// Members whose text in the IDE is not what the file holds (or that are not in the file at all). Graphical
    /// bodies are left out: XAE writes those to the file in the same call. The aspect about to be overwritten is
    /// left out as well.
    /// </summary>
    private static List<(string TreePath, bool Missing)> MembersNotOnDisk(string filePath, List<MemberSnapshot> snapshot, string targetPath, bool targetImplementation)
    {
        var pending = new List<(string, bool)>();
        foreach (var member in snapshot)
        {
            var isTarget = member.TreePath.Equals(targetPath, StringComparison.OrdinalIgnoreCase);
            var disk = PlcObjectFile.Find(filePath, member.Names);
            if (disk is null)
            {
                pending.Add((member.TreePath, true));
                continue;
            }
            var declarationPending = member.Declaration is not null && !(isTarget && !targetImplementation) &&
                                     !PlcCodeComparison.Same(member.Declaration, disk.Declaration ?? "");
            var implementationPending = member.Implementation is not null && !(isTarget && targetImplementation) &&
                                        GraphicalCodeRenderer.RootTag(member.Implementation) is null &&
                                        !PlcCodeComparison.Same(member.Implementation, disk.Implementation ?? "");
            if (declarationPending || implementationPending)
                pending.Add((member.TreePath, false));
        }
        return pending;
    }

    /// <summary>
    /// After a graphical write: compares every other member with the snapshot and writes back text (declarations,
    /// ST bodies) that changed. What cannot be put back (a member that is gone, a changed diagram) goes to
    /// <paramref name="lost"/>, which fails the write.
    /// </summary>
    private void RestoreMembers(object sysManager, PlcFileLocation location, List<MemberSnapshot> snapshot, string targetPath, bool targetImplementation,
        List<string> warnings, List<string> lost)
    {
        foreach (var member in snapshot)
        {
            var isTarget = member.TreePath.Equals(targetPath, StringComparison.OrdinalIgnoreCase);
            if (TryLookupTreeItem(sysManager, member.TreePath) is not { } now)
            {
                lost.Add($"{member.TreePath} no longer exists (it was in the IDE but not in the file)");
                continue;
            }

            foreach (var implementation in new[] { false, true })
            {
                var before = implementation ? member.Implementation : member.Declaration;
                if (before is null || (isTarget && implementation == targetImplementation))
                    continue;
                var current = ReadAspect(now, implementation);
                if (current is null || string.Equals(current, before, StringComparison.Ordinal) || PlcCodeComparison.Same(current, before))
                    continue;

                var what = $"the {(implementation ? "implementation" : "declaration")} of {member.TreePath}";
                if (GraphicalCodeRenderer.RootTag(before) is not null)
                {
                    lost.Add($"{what} (a diagram) changed");
                    continue;
                }
                try
                {
                    WriteAspect(now, implementation, before);
                    SaveDocumentsOf(location.FilePath);
                    var again = TryLookupTreeItem(sysManager, member.TreePath);
                    if (again is not null && PlcCodeComparison.Same(ReadAspect(again, implementation), before))
                    {
                        warnings.Add($"The graphical write reverted {what} to its file state ({(string.IsNullOrWhiteSpace(current) ? "empty" : $"{current.Length} characters")}); " +
                                     $"the text the IDE held before ({before.Length} characters) was written back.");
                        if (_written.Entries.Any(e => e.Implementation == implementation && e.TreePath.Equals(member.TreePath, StringComparison.OrdinalIgnoreCase)))
                            _written.Record(member.TreePath, implementation, before, location.FilePath, member.Names);
                        now = again;
                    }
                    else
                    {
                        lost.Add($"{what} reverted to {(string.IsNullOrWhiteSpace(current) ? "empty" : "older text")} and writing it back did not hold");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lost.Add($"{what} reverted to {(string.IsNullOrWhiteSpace(current) ? "empty" : "older text")} and writing it back failed ({UnwrapComMessage(ex)})");
                }
            }
        }
    }

    private static bool? DiskHolds(string filePath, IReadOnlyList<string> names, bool implementation, string text)
    {
        var disk = PlcObjectFile.Find(filePath, names);
        if (disk is null)
            return false;
        return PlcCodeComparison.Same(implementation ? disk.Implementation ?? "" : disk.Declaration ?? "", text);
    }

    /// <summary>
    /// Makes XAE write a POU file whose pending text no document save brought to disk: a declaration write on
    /// the owning object saves the whole file at once (measured on 3.1.4024.22/.78 and 4026.27), so the owner's
    /// declaration is set to its own current text, followed by a save of the file's documents.
    /// </summary>
    private void NudgeOwnerSave(PlcFileLocation location)
    {
        try
        {
            if (location.Owner is ITcPlcDeclaration declaration)
            {
                var text = RetryIfComBusy(() => declaration.DeclarationText);
                if (!string.IsNullOrEmpty(text))
                    RetryIfComBusy(() => declaration.DeclarationText = text);
            }
            SaveDocumentsOf(location.FilePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not make XAE save '{File}'.", location.FilePath);
        }
    }

    // ---- save, close, later checks ---------------------------------------------------------------------------

    /// <summary>
    /// Compares the objects this session wrote with the IDE and, with <paramref name="disk"/>, with their files.
    /// With <paramref name="repair"/> a file that lacks the IDE's text gets one more targeted save before it is
    /// reported. Only with <paramref name="acknowledge"/> (save_project) do reported findings change what later
    /// checks compare with; a build only looks, so the save after it reports the same losses.
    /// </summary>
    private IReadOnlyList<WrittenObjectFinding> CheckWrittenObjects(bool disk, bool repair, bool acknowledge)
    {
        if (_written.Count == 0 || _openProjectPath is null)
            return [];
        try
        {
            var sysManager = GetOrCreateSysManager();
            string? ReadIde(WrittenObjectTracker.Entry entry)
                => TryLookupTreeItem(sysManager, entry.TreePath) is { } item ? ReadAspect(item, entry.Implementation) : null;
            static string? ReadDisk(WrittenObjectTracker.Entry entry)
                => PlcObjectFile.Find(entry.File!, entry.Names!) is { } member ? (entry.Implementation ? member.Implementation : member.Declaration) ?? "" : null;

            var findings = _written.Check(ReadIde, disk ? ReadDisk : null);
            if (repair)
            {
                foreach (var path in findings.Where(f => f.Where == "disk" && f.State != "unknown").Select(f => f.TreePath).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (TryLookupTreeItem(sysManager, path) is { } item && TryLocate(item) is { } location)
                    {
                        SaveDocumentsOf(location.FilePath);
                        NudgeOwnerSave(location);
                    }
                }
            }
            // The first pass changed nothing in the tracker; this one is the result (and, for a save, the acknowledgement).
            return repair || acknowledge ? _written.Check(ReadIde, disk ? ReadDisk : null, acknowledge) : findings;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not check the objects written in this session.");
            return [new WrittenObjectFinding("", "", "IDE", "unknown", false, $"The objects written in this session could not be checked: {UnwrapComMessage(ex)}")];
        }
    }

    /// <summary>
    /// Saves everything (File.SaveAll) and then checks the result instead of trusting the command: documents that
    /// are still unsaved, and every object this session wrote, in the IDE and in its file. Text that was written
    /// and is empty now, is the text from before the write again, belongs to an object that no longer exists, or
    /// is in the IDE but not in the file after the save, fails the result. A failed IDE comparison is reported by
    /// one save; the state found then is what later saves compare with.
    /// </summary>
    public Task<AutomationOperationResult> SaveAllAsync(string safetyReason, CancellationToken ct) =>
        RunAsync(() => SaveAllCore(safetyReason));

    /// <summary><see cref="SaveAllAsync"/> on the IDE thread.</summary>
    private AutomationOperationResult SaveAllCore(string safetyReason)
        {
            try
            {
                // Tree mutations (CreateChild/DeleteChild) update the IDE's in-memory project; the
                // .plcproj/.tsproj on disk only follow on a save (builds and configuration
                // activation save implicitly). Without an explicit save, closing discards the
                // structural changes while the created/deleted files on disk stay — leaving the
                // project referencing deleted objects or orphaning new ones.
                var dte = GetOrCreateDte();
                RetryIfComBusy(() => dte.ExecuteCommand("File.SaveAll"));
            }
            catch (Exception ex)
            {
                return new AutomationOperationResult(Applied: true, Succeeded: false, ex.Message, safetyReason, Detail: null);
            }

            _unsavedTreeChanges.Clear();
            var checkedCount = _written.Count;
            var findings = CheckWrittenObjects(disk: true, repair: true, acknowledge: true);
            var warnings = findings.Where(f => !f.Loud).Select(f => f.Message).ToList();
            var unsaved = UnsavedDocuments();
            if (unsaved.Count > 0)
                warnings.Add($"Still unsaved in XAE after File.SaveAll: {string.Join(", ", unsaved)}.");
            var loud = findings.Where(f => f.Loud).Select(f => f.Message).ToList();
            return loud.Count > 0
                ? new AutomationOperationResult(Applied: true, Succeeded: false,
                    "File.SaveAll ran, but written code is missing: " + string.Join(" | ", loud), safetyReason,
                    "The project was saved; the objects named in Error do not hold the text this session wrote.", warnings.Count > 0 ? warnings : null)
                : new AutomationOperationResult(Applied: true, Succeeded: true, Error: null, safetyReason,
                    "Saved all open documents and project files." +
                    (checkedCount > 0 ? $" Checked {checkedCount} code aspect(s) written in this session against the IDE and the files on disk." : ""),
                    warnings.Count > 0 ? warnings : null);
        }

    public Task<ProjectInfo> CloseProjectAsync(CancellationToken ct) => CloseProjectAsync(discardUnsaved: true, ct);

    /// <summary>
    /// Closes the solution without saving. Unless <paramref name="discardUnsaved"/> is set, the close is refused
    /// while the IDE has unsaved documents, holds code this session wrote that is not in its file, or PLC objects
    /// were created, deleted or imported through this session since the last save: closing would discard that
    /// without any prompt (an ST body written on 3.1.4024 lives only in the IDE until a save; a created object's
    /// file stays on disk while the project file that lists it is dropped). Other unsaved project changes
    /// (libraries, tasks, I/O, links, edits made by hand in XAE's tree) are not tracked here.
    /// </summary>
    public Task<ProjectInfo> CloseProjectAsync(bool discardUnsaved, CancellationToken ct) =>
        RunAsync(() =>
        {
            RefreshAttachedProject();
            if (_dte is { } dte && _openProjectPath is { } path)
            {
                if (!discardUnsaved && PendingWork() is { Count: > 0 } pending)
                    return new ProjectInfo(Open: true, path, TryGetString(() => (string)dte.Solution.FullName),
                        Error: "Not closed: closing discards work that is not on disk. Run save_project first, or pass discardUnsaved=true to drop it.",
                        Unsaved: pending);

                RetryIfComBusy(() => dte.Solution.Close(SaveFirst: false));
                var closed = new ProjectInfo(Open: false, path, FullName: null);
                _openProjectPath = null;
                _selectedTwinCatProject = null;
                _written.Clear();
                _blockedObjects.Clear();
                _unsavedTreeChanges.Clear();
                ReleaseComObject(ref _sysManager);
                return closed;
            }

            return new ProjectInfo(Open: false, Path: null, FullName: null);
        });

    /// <summary>
    /// PLC objects created, deleted or imported since the last save_project: the project file that lists them is
    /// only written by a save, so closing without one leaves orphan files or a project that names deleted objects.
    /// </summary>
    private readonly List<string> _unsavedTreeChanges = [];

    private void NoteTreeChange(string what)
    {
        if (_unsavedTreeChanges.Count < 50)
            _unsavedTreeChanges.Add(what);
    }

    /// <summary>Unsaved documents, tree changes not saved yet, and written objects whose file does not hold the IDE's text.</summary>
    private List<string> PendingWork()
    {
        var pending = UnsavedDocuments().Select(d => $"{d} (unsaved document)").ToList();
        pending.AddRange(_unsavedTreeChanges.Select(c => $"{c} (project tree change not saved to the project file)"));
        if (_written.Count == 0)
            return pending;
        try
        {
            var sysManager = GetOrCreateSysManager();
            foreach (var entry in _written.Entries)
            {
                if (entry.File is null || TryLookupTreeItem(sysManager, entry.TreePath) is not { } item || ReadAspect(item, entry.Implementation) is not { } ide)
                    continue;
                var member = PlcObjectFile.Find(entry.File, entry.Names!);
                var disk = member is null ? null : (entry.Implementation ? member.Implementation : member.Declaration) ?? "";
                if (disk is null || !PlcCodeComparison.Same(ide, disk))
                    pending.Add($"{entry.TreePath} ({entry.Aspect}: {ide.Length} characters in the IDE, {(disk is null ? "not in the file" : $"{disk.Length} in the file")})");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not compare written objects with their files before closing.");
        }
        return pending;
    }

    /// <summary>
    /// Runs IDE work that can raise a modal prompt (a save of a document, a graphical write on a file with
    /// unsaved changes) while watching the XAE process for dialogs: a dialog is reported with its title and text
    /// and never answered. The call itself keeps waiting in XAE until somebody answers the dialog there.
    /// </summary>
    private async Task<T> RunWatchingDialogsAsync<T>(Func<T> work, string what, CancellationToken ct, bool includeOwnerless = false)
    {
        var call = RunAsync(work);
        while (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(2), ct));
            ct.ThrowIfCancellationRequested();
            if (call.IsCompleted)
                break;
            var pid = XaeProcessId;
            if (pid > 0 && Hmi.HmiIdeGuard.FindModalDialogs(pid, includeOwnerless) is { Count: > 0 } dialogs)
                throw new XaeDialogBlockedException(pid, dialogs, what);
        }
        return await call;
    }

    /// <summary>
    /// Sets a declaration or implementation. While XAE rejects the call as busy, it is retried, but a modal dialog of
    /// the XAE process ends the wait at once with <see cref="XaeDialogBlockedException"/> instead of retrying for a
    /// minute: the dialog is reported, never answered.
    /// </summary>
    private void WriteAspectWatched(object item, bool implementation, string text, string what)
        => RetryWatchingDialogs<object?>(() =>
        {
            if (implementation)
                ((ITcPlcImplementation)item).ImplementationText = text;
            else
                ((ITcPlcDeclaration)item).DeclarationText = text;
            return null;
        }, what);

    /// <summary>Reads a declaration or implementation like <see cref="ReadAspect"/>, ending the busy retry when a dialog shows.</summary>
    private string? ReadAspectWatched(object item, bool implementation, string what)
        => implementation
            ? item is ITcPlcImplementation impl ? RetryWatchingDialogs(() => impl.ImplementationText, what) ?? "" : null
            : item is ITcPlcDeclaration decl ? RetryWatchingDialogs(() => decl.DeclarationText, what) ?? "" : null;

    private T RetryWatchingDialogs<T>(Func<T> call, string what, int maxAttempts = 120, int delayMs = 500)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return call();
            }
            catch (Exception ex) when (IsComBusy(ex) || (ex is MissingMemberException && (ex.Message.Contains("0x80010001", StringComparison.OrdinalIgnoreCase) ||
                                                                                         ex.Message.Contains("0x8001010A", StringComparison.OrdinalIgnoreCase))))
            {
                var pid = XaeProcessId;
                if (pid > 0 && Hmi.HmiIdeGuard.FindModalDialogs(pid) is { Count: > 0 } dialogs)
                    throw new XaeDialogBlockedException(pid, dialogs, what);
                if (attempt >= maxAttempts)
                    throw;
                Thread.Sleep(delayMs);
            }
        }
    }
}
