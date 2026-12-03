using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>Options of a PLC object delete.</summary>
/// <param name="DryRun">Check and report what would be deleted; take no backup and delete nothing.</param>
/// <param name="ExpectedDeclarationHash">The DeclarationHash the caller read; a different one is a conflict.</param>
/// <param name="ExpectedImplementationHash">The ImplementationHash (BodyHash) the caller read; a different one is a conflict.</param>
public sealed record PlcDeleteOptions(bool DryRun = false, string? ExpectedDeclarationHash = null, string? ExpectedImplementationHash = null);

/// <summary>
/// The IDE write protocol around PLC code (hardening plan section 2): one writer per solution across server
/// processes, a durable backup of the object and every child read from the IDE before each write and delete, a
/// refusal while the PLC is logged in, the open editors, and the restore of a backup.
/// </summary>
public sealed partial class XaeShellSession
{
    /// <summary>
    /// Whether a deleted object that owns its native file may be restored by importing that file (CreateChild 58).
    /// Proven by <c>PlcWriteProtocolE2eTests</c> on 3.1.4026.27 (64-bit and 32-bit shell) for a function block with an
    /// action, a method and a property: the object comes back at its tree path with its GUID, XAE writes the file into
    /// the project folder, and every part has the backup's hash. See docs/GRAPHICAL_PROBES.md, section 7.
    /// </summary>
    internal static bool NativeImportRestoreProven { get; set; } = true;

    private PlcBackupStore? _backupStore;
    private volatile bool _pendingSetterCalled;
    private volatile string? _pendingBackupPath;

    /// <summary>Where backups go (AutomationOptions.PlcBackupRoot, TWINCAT_MCP_PLC_BACKUP, or %LOCALAPPDATA%\TwinCatMcp\plc-backup).</summary>
    internal PlcBackupStore BackupStore => _backupStore ??= new PlcBackupStore(_options.PlcBackupRoot, _options.PlcBackupMaxAgeDays, _options.PlcBackupMaxCount);

    private static readonly Regex IoAddress = new(@"^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+AT\s+%[IQ]", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>One part of an object as the IDE holds it.</summary>
    private sealed record PartSnapshot(string TreePath, string? Kind, string? Declaration, string? Implementation, string? File, IReadOnlyList<string>? Names)
    {
        public string? Guid => File is not null && Names is not null ? PlcObjectFile.Find(File, Names)?.Id : null;
    }

    /// <summary>Takes the solution's write lock (<see cref="PlcWriteLock"/>); <paramref name="refusal"/> says why it could not be taken.</summary>
    private IDisposable? AcquireWriteLock(List<string> warnings, out string? refusal)
    {
        refusal = null;
        RefreshAttachedProject();
        if (_openProjectPath is not { } solution)
            return null; // nothing is open; the lookup that follows reports that
        var held = PlcWriteLock.TryAcquire(solution, PlcWriteLock.DefaultTimeout, out var abandoned, out var denied);
        if (held is null && denied is not null)
        {
            refusal = denied;
            return null;
        }
        if (held is null)
        {
            refusal = $"Another TwinCAT MCP server process is writing to '{Path.GetFileName(solution)}' and did not finish within {PlcWriteLock.DefaultTimeout.TotalSeconds:0} s. " +
                      "Nothing was written; retry when it is done.";
            return null;
        }
        if (abandoned)
            warnings.Add("A server process that ended while it wrote to this solution left its write lock behind; its last write may be incomplete.");
        return held;
    }

    /// <summary>
    /// Whether XAE is logged in to a PLC, read from the IDE's debugger mode (design mode means offline) without
    /// changing anything. Null when it cannot be read. TwinCAT's login runs in the IDE's debugger; this was not
    /// checked against a logged-in PLC, because the probes never log in.
    /// </summary>
    private bool? PlcLoginState()
    {
        if (_dte is not { } dte)
            return null;
        try
        {
            const int DesignMode = 1; // EnvDTE.dbgDebugMode.dbgDesignMode
            var mode = RetryIfComBusy(() => Convert.ToInt32(dte.Debugger.CurrentMode));
            return mode != DesignMode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not read the IDE's debugger mode.");
            return null;
        }
    }

    /// <summary>Editors of a PLC object file that are open in a window (hidden member documents are left out); "(unsaved)" marks dirty ones.</summary>
    private List<string> OpenEditorsOf(string filePath)
        => DocumentsOf(filePath, (document, name) =>
        {
            var windows = 0;
            try { windows = (int)document.Windows.Count; }
            catch (Exception ex) when (!IsComBusy(ex)) { }
            if (windows == 0)
                return null;
            bool saved;
            try { saved = (bool)document.Saved; }
            catch (Exception ex) when (!IsComBusy(ex)) { saved = true; }
            return DocumentLabel(name) + (saved ? "" : " (unsaved)");
        });

    /// <summary>Unsaved IDE documents of one PLC object file, without saving them.</summary>
    private List<string> UnsavedDocumentsOf(string filePath)
        => DocumentsOf(filePath, (document, name) =>
        {
            try { return (bool)document.Saved ? null : DocumentLabel(name); }
            catch (Exception ex) when (!IsComBusy(ex)) { return null; }
        });

    private List<string> DocumentsOf(string filePath, Func<dynamic, string, string?> select)
    {
        var result = new List<string>();
        if (_dte is not { } dte)
            return result;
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
                    var name = TryGetString(() => (string)document.FullName);
                    if (string.IsNullOrEmpty(name) || !DocumentBelongsTo(name, filePath))
                        continue;
                    if (select(document, name) is { } entry)
                        result.Add(entry);
                }
                catch (Exception ex) when (!IsComBusy(ex)) { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "Could not go through the IDE's documents for '{File}'.", filePath);
        }
        return result;
    }

    /// <summary>
    /// What a backup collects below an object: the parts with text, the tree items without text (a visualization, a
    /// text list ...), the native files of the objects that own one (for a folder), and whether the walk stopped at a limit.
    /// </summary>
    private sealed record CollectedParts(List<PartSnapshot> Parts, List<string> WithoutText, List<string> ObjectFiles, string? Truncated);

    /// <summary>The most parts and the deepest level a backup walks; beyond them the backup is incomplete.</summary>
    internal const int MaxBackupParts = 2000, MaxBackupDepth = 8;

    /// <summary>
    /// The object and every part below it, as the IDE holds them: its actions, methods, properties, accessors and
    /// transitions (also inside folders of the POU), and for a folder the objects in it. The object comes first.
    /// </summary>
    private List<PartSnapshot> CollectParts(object item, string treePath, PlcFileLocation? location) => CollectAll(item, treePath, location).Parts;

    private CollectedParts CollectAll(object item, string treePath, PlcFileLocation? location)
    {
        var parts = new List<PartSnapshot>();
        var withoutText = new List<string>();
        var files = new List<string>();
        string? truncated = null;
        Walk(item, treePath, location?.FilePath, location?.Names, depth: 0, root: true);
        return new CollectedParts(parts, withoutText, files, truncated);

        void Walk(object node, string path, string? file, IReadOnlyList<string>? names, int depth, bool root)
        {
            if (parts.Count >= MaxBackupParts)
            {
                truncated ??= $"more than {MaxBackupParts} parts";
                return;
            }
            var declaration = ReadAspect(node, implementation: false);
            var implementation = ReadAspect(node, implementation: true);
            var kind = DescribeItem(node);
            if (root || declaration is not null || implementation is not null)
                parts.Add(new PartSnapshot(path, kind, declaration, implementation, file, names));
            else if (kind != "Folder")
                withoutText.Add($"{path} ({kind})");
            if (!root && file is not null && names is { Count: 1 })
                files.Add(file);
            var count = TryGetInt(() => Convert.ToInt32(ComGet(node, "ChildCount")));
            if (depth >= MaxBackupDepth)
            {
                if (count > 0)
                    truncated ??= $"'{path}' is more than {MaxBackupDepth} levels deep";
                return;
            }
            for (var i = 1; i <= count; i++)
            {
                if (TryGetComChild(node, i) is not { } child)
                    continue;
                var type = TryGetInt(() => Convert.ToInt32(ComGet(child, "ItemType")));
                var name = TryGetString(() => (string)ComGet(child, "Name")!);
                var childPath = TryGetString(() => (string)ComGet(child, "PathName")!) ?? (name is null ? null : $"{path}^{name}");
                if (name is null || childPath is null)
                    continue;
                if (MemberItemTypes.Contains(type))
                    Walk(child, childPath, file, names is null ? null : [.. names, name], depth + 1, root: false);
                else if (type == PlcObjectKinds.Folder)
                    // A folder inside a POU is not a level in the file; a folder of the project has no file.
                    Walk(child, childPath, file, names, depth + 1, root: false);
                else
                {
                    var located = TryLocate(child);
                    Walk(child, childPath, located?.FilePath, located?.Names, depth + 1, root: false);
                }
            }
        }
    }

    /// <summary>
    /// Writes a backup of the object and every part below it (read from the IDE) and prunes old backups. For a delete
    /// the native file is copied too. Throws when the backup cannot be written completely; the caller then changes nothing.
    /// </summary>
    private string TakeBackup(object item, string treePath, string operation, string? aspect, string? sha256Before, PlcFileLocation? location, bool forDelete)
    {
        var collected = CollectAll(item, treePath, location);
        if (forDelete && collected.Truncated is { } limit)
            throw new InvalidDataException($"The backup would be incomplete: {limit}.");
        var parts = collected.Parts;
        var root = parts[0];
        var notes = new List<string>();
        if (collected.Truncated is { } stopped)
            notes.Add($"The backup stopped at a limit ({stopped}); parts beyond it are not in it.");
        if (collected.WithoutText.Count > 0)
            notes.Add($"Tree items without a declaration or implementation (only their native file, if listed, is in the backup): {string.Join(", ", collected.WithoutText.Take(50))}" +
                      (collected.WithoutText.Count > 50 ? $" and {collected.WithoutText.Count - 50} more." : "."));
        var unsaved = new List<string>();
        foreach (var file in parts.Select(p => p.File).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            unsaved.AddRange(UnsavedDocumentsOf(file).Select(d => $"{d} (unsaved document)"));
        foreach (var part in parts.Where(p => p.File is not null && p.Names is not null))
        {
            var disk = PlcObjectFile.Find(part.File!, part.Names!);
            if (disk is null)
                unsaved.Add($"{part.TreePath} (not in its file yet)");
            else if ((part.Declaration is not null && !PlcCodeComparison.Same(part.Declaration, disk.Declaration ?? "")) ||
                     (part.Implementation is not null && !PlcCodeComparison.Same(part.Implementation, disk.Implementation ?? "")))
                unsaved.Add($"{part.TreePath} (the IDE text differs from the file)");
        }

        var segments = treePath.Split('^');
        var request = new PlcBackupRequest(operation, treePath,
            ParentTreePath: segments.Length > 1 ? string.Join('^', segments[..^1]) : null,
            Project: segments.Length > 1 ? segments[1] : null,
            Kind: root.Kind,
            Language: root.Implementation is null ? null : GraphicalLanguage(root.Implementation) ?? "ST",
            Guid: root.Guid,
            HadUnsavedChanges: unsaved.Count > 0,
            UnsavedDocuments: unsaved,
            Parts: parts.Select(p => new PlcBackupPartText(p.TreePath, p.Kind, p.Guid, p.Declaration, p.Implementation, p.Names)).ToList(),
            Aspect: aspect,
            Sha256Before: sha256Before,
            NativeFile: forDelete ? location?.FilePath : null,
            FileOwner: location is { Names.Count: 1 },
            Notes: notes,
            ChildNativeFiles: forDelete
                ? collected.ObjectFiles.Where(f => !string.Equals(f, location?.FilePath, StringComparison.OrdinalIgnoreCase)).ToList()
                : null);
        var folder = BackupStore.Create(request);
        try { BackupStore.Prune(keep: folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Pruning old PLC backups failed.");
        }
        return folder;
    }

    // ---- delete -------------------------------------------------------------------------------------------

    public async Task<AutomationOperationResult> DeletePlcObjectAsync(string treePath, string safetyReason, CancellationToken ct)
    {
        var result = await DeletePlcObjectAsync(treePath, new PlcDeleteOptions(), safetyReason, ct);
        return new AutomationOperationResult(result.Applied, result.Succeeded, result.Error, result.SafetyReason, result.Detail, result.Warnings);
    }

    /// <summary>
    /// Deletes a PLC object (with all its children) through its parent's DeleteChild, after a durable backup: every
    /// part's declaration and implementation from the IDE, the native file and a PLCopen export. A dry run reports
    /// what would go, with the hashes; a hash the caller passes must match the current one. Refused while logged in.
    /// </summary>
    public async Task<PlcDeleteResult> DeletePlcObjectAsync(string treePath, PlcDeleteOptions options, string safetyReason, CancellationToken ct)
    {
        try
        {
            return await RunWatchingDialogsAsync(() => DeleteCore(treePath, options, safetyReason), $"the delete of '{treePath}'", ct);
        }
        catch (XaeDialogBlockedException blocked)
        {
            return new PlcDeleteResult(Applied: !options.DryRun, Succeeded: false, treePath, safetyReason, blocked.Message, Detail: null,
                BackupPath: options.DryRun ? null : _pendingBackupPath, Blocked: true, BlockingDialog: blocked.Title);
        }
    }

    private PlcDeleteResult DeleteCore(string treePath, PlcDeleteOptions options, string safetyReason)
    {
        _pendingBackupPath = null;
        var warnings = new List<string>();
        if (!options.DryRun && BlockedReason(treePath) is { } blockedBy)
            return new PlcDeleteResult(Applied: false, Succeeded: false, treePath, safetyReason, blockedBy.Replace("Nothing was written.", "Nothing was deleted.", StringComparison.Ordinal), Detail: null);
        IDisposable? writeLock = null;
        if (!options.DryRun)
        {
            writeLock = AcquireWriteLock(warnings, out var busy);
            if (busy is not null)
                return new PlcDeleteResult(Applied: false, Succeeded: false, treePath, safetyReason, busy, Detail: null);
        }
        string? backup = null;
        var deleting = false;
        try
        {
            var sysManager = GetOrCreateSysManager();
            var item = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
            var kind = DescribeItem(item);
            var location = TryLocate(item);
            var collected = CollectAll(item, treePath, location);
            var parts = collected.Parts;
            var root = parts[0];
            var declarationHash = root.Declaration is null ? null : PlcWriteProtocol.Hash(root.Declaration);
            var implementationHash = root.Implementation is null ? null : PlcWriteProtocol.Hash(root.Implementation);
            var partPaths = parts.Select(p => p.TreePath).ToList();

            bool? restorable = null;
            PlcDeleteResult Result(bool applied, bool succeeded, string? error, string? detail, bool conflict = false, string? currentHash = null) =>
                new(applied, succeeded, treePath, safetyReason, error, detail, partPaths, backup, conflict, currentHash, declarationHash, implementationHash,
                    warnings.Count > 0 ? warnings : null, Restorable: restorable);

            foreach (var (expected, text, what) in new[] { (options.ExpectedDeclarationHash, root.Declaration, "declaration"), (options.ExpectedImplementationHash, root.Implementation, "implementation") })
            {
                if (string.IsNullOrWhiteSpace(expected))
                    continue;
                if (text is null)
                    return Result(false, false, $"'{treePath}' has no {what}, so expected{char.ToUpperInvariant(what[0])}{what[1..]}Hash cannot match. Nothing was deleted.", null, conflict: true);
                if (PlcWriteProtocol.CheckExpected(text, expected, $"{what} of '{treePath}'") is { } conflict)
                    return Result(false, false, conflict.Message.Replace("Nothing was written.", "Nothing was deleted.", StringComparison.Ordinal), null, conflict: true, conflict.CurrentHash);
            }

            // Variables bound to I/O: their links are kept by the system project, outside the object and its backup.
            var ioVariables = parts.Where(p => p.Declaration is not null)
                .SelectMany(p => IoAddress.Matches(p.Declaration!).Select(m => $"{m.Groups["name"].Value} ({p.TreePath.Split('^')[^1]})"))
                .Distinct().ToList();
            if (ioVariables.Count > 0)
                warnings.Add($"Variables with %I/%Q addresses: {string.Join(", ", ioVariables.Take(20))}{(ioVariables.Count > 20 ? " ..." : "")}. " +
                             "Their I/O links may not survive a delete and a later restore; do not build or save between the two.");

            // A backup that stopped at a limit is not a backup of what goes: refuse rather than delete more than is kept.
            if (collected.Truncated is { } limit)
                return Result(false, false, $"'{treePath}' is too large for a complete backup ({limit}). Delete smaller parts of it one by one. Nothing was deleted.", null);
            if (collected.WithoutText.Count > 0)
                warnings.Add($"{collected.WithoutText.Count} item(s) below '{treePath}' have no declaration or implementation, so the backup holds no text for them " +
                             $"(only their native file when it has one): {string.Join(", ", collected.WithoutText.Take(20))}{(collected.WithoutText.Count > 20 ? " ..." : "")}.");

            // Whether restore_plc_object_backup can bring it back: only an object that owns its native file, by the native import.
            restorable = PlcRestorePlanner.CanRecreate(location is not null, location is { Names.Count: 1 }, treePath.Contains('^'), NativeImportRestoreProven);
            var restoreText = restorable == true
                ? "restore_plc_object_backup brings it back."
                : $"restore_plc_object_backup cannot bring it back: {(kind == "Folder" ? "a folder" : location is { Names.Count: > 1 } ? "a member (action, method, property, transition)" : "this object")} " +
                  "has no proven route to be recreated. The backup holds the texts" + (kind == "Folder" ? " and the native files of the objects in it" : "") + "; recreate it by hand if it is needed.";
            if (restorable == false)
                warnings.Add(restoreText);

            var detail = $"'{treePath}' ({kind}) with {parts.Count - 1} part(s) below it.";
            if (options.DryRun)
                return Result(false, true, null, "Would delete " + detail + (restorable == true
                    ? " A backup of every part and the native file is taken first; " + restoreText
                    : " A backup of the texts is taken first, but " + restoreText));

            if (PlcLoginState() is true)
                return Result(false, false, "The PLC project is logged in (XAE is in online mode). Log out in XAE, then retry. Nothing was deleted.", null);

            if (location is not null && OpenEditorsOf(location.FilePath) is { Count: > 0 } editors)
                warnings.Add($"Open in XAE: {string.Join(", ", editors)}. The delete closes them.");

            try
            {
                backup = TakeBackup(item, treePath, "delete", aspect: null, sha256Before: implementationHash ?? declarationHash, location, forDelete: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return Result(false, false, $"The backup before the delete could not be written ({ex.Message}). Nothing was deleted.", null);
            }
            _pendingBackupPath = backup;
            ExportIntoBackup(treePath, kind, backup);
            if (ioVariables.Count > 0)
                BackupStore.AddNotes(backup, [$"Variables with I/O addresses: {string.Join(", ", ioVariables)}. Their links live in the system project and are not in this backup."]);

            // ITcSmTreeItem has no "Delete" member on the item itself: the parent's DeleteChild(name) removes a child by name.
            var parent = ComGet(item, "Parent")!;
            var itemName = (string)ComGet(item, "Name")!;
            deleting = true;
            ComInvoke(parent, "DeleteChild", itemName);
            _written.Forget(treePath);
            NoteTreeChange($"deleted {treePath}");
            var gone = TryLookupTreeItem(sysManager, treePath) is null;
            BackupStore.Complete(backup, null, gone ? "deleted" : "DeleteChild returned, but the object still resolves");
            return gone
                ? Result(true, true, null, $"Deleted {detail} The backup is in BackupPath; {restoreText}")
                : Result(true, false, $"DeleteChild returned, but '{treePath}' still resolves.", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            if (backup is not null)
                BackupStore.Complete(backup, null, $"delete failed: {UnwrapComMessage(ex)}");
            return new PlcDeleteResult(Applied: deleting, Succeeded: false, treePath, safetyReason, UnwrapComMessage(ex), Detail: null, BackupPath: backup,
                Warnings: warnings.Count > 0 ? warnings : null);
        }
        finally
        {
            writeLock?.Dispose();
        }
    }

    /// <summary>Exports the object as PLCopen XML into the backup folder; a failure is a note in the manifest, not an error.</summary>
    private void ExportIntoBackup(string treePath, string kind, string backup)
    {
        try
        {
            var (projectPath, relativePath) = SplitPlcProjectPath(treePath);
            var selection = PlcOpenSelection.FromRelativePath(relativePath);
            if (selection.Length == 0)
                throw new ArgumentException("the object is the PLC project itself");
            var relative = Path.Combine("plcopen", treePath.Split('^')[^1] + ".plcopen.xml");
            var target = Path.Combine(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var iecProject = ComInvoke(GetOrCreateSysManager(), "LookupTreeItem", projectPath)!;
            ComInvoke(iecProject, "PlcOpenExport", target, selection);
            if (File.Exists(target) && new FileInfo(target).Length > 0)
                BackupStore.AddPlcOpenExport(backup, relative);
            else
                BackupStore.AddNotes(backup, [$"The PLCopen export of this {kind} wrote no file."]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            BackupStore.AddNotes(backup, [$"The PLCopen export of this {kind} failed: {UnwrapComMessage(ex)}"]);
        }
    }

    // ---- restore ------------------------------------------------------------------------------------------

    /// <summary>
    /// Restores a backup. A dry run (the default of the tool) plans it: per part, whether it would be written, is
    /// unchanged, is missing or is refused, with a diff from the current text to the backup. A real restore of an
    /// existing object first backs up its current state, then writes each differing declaration and implementation
    /// through the write pipeline (exact text, read back). A deleted object comes back only by a proven route.
    /// </summary>
    public async Task<PlcRestoreResult> RestorePlcObjectBackupAsync(string backupPath, bool dryRun, string safetyReason, CancellationToken ct)
    {
        PlcBackup backup;
        try
        {
            backup = BackupStore.Load(backupPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return new PlcRestoreResult(false, false, dryRun, backupPath, null, "refused", $"{ex.Message} Nothing was restored.", safetyReason, []);
        }
        try
        {
            return await RunWatchingDialogsAsync(() => RestoreCore(backup, dryRun, safetyReason), $"the restore of '{backup.Manifest.TreePath}'", ct);
        }
        catch (XaeDialogBlockedException blocked)
        {
            return new PlcRestoreResult(Applied: !dryRun, Succeeded: false, dryRun, backup.Folder, backup.Manifest.TreePath, "unknown", blocked.Message, safetyReason,
                [new PlcRestorePartResult(backup.Manifest.TreePath, "object", "Unknown", $"XAE shows the dialog '{blocked.Title}'")]);
        }
    }

    private PlcRestoreResult RestoreCore(PlcBackup backup, bool dryRun, string safetyReason)
    {
        var manifest = backup.Manifest;
        var warnings = new List<string>();
        IDisposable? writeLock = null;
        if (!dryRun)
        {
            writeLock = AcquireWriteLock(warnings, out var busy);
            if (busy is not null)
                return new PlcRestoreResult(false, false, dryRun, backup.Folder, manifest.TreePath, "refused", busy, safetyReason, []);
        }
        try
        {
            var sysManager = GetOrCreateSysManager();
            var current = CurrentStates(sysManager, manifest);
            var plan = PlcRestorePlanner.Plan(manifest, current.States, NativeImportRestoreProven);
            if (manifest.HadUnsavedChanges)
                warnings.Add("The backup was taken while the object had unsaved changes in XAE; it holds the IDE's text, which may differ from the file in the backup.");

            if (dryRun)
            {
                var planned = plan.Steps.Select(step =>
                {
                    string? diff = null;
                    if (step.Action == "Write" && step.Aspect != "object" && current.Texts.TryGetValue(step.TreePath, out var now) &&
                        manifest.Parts.FirstOrDefault(p => p.TreePath.Equals(step.TreePath, StringComparison.OrdinalIgnoreCase)) is { } part)
                    {
                        var (declaration, implementation) = backup.TextOf(part);
                        var (from, to) = step.Aspect == "declaration" ? (now.Declaration, declaration) : (now.Implementation, implementation);
                        if (from is not null && to is not null)
                            diff = PlcWriteProtocol.Preview(from, to, $"{step.TreePath.Split('^')[^1]}/{step.Aspect}").Diff;
                    }
                    return new PlcRestorePartResult(step.TreePath, step.Aspect, step.Action, step.Detail, diff);
                }).ToList();
                return new PlcRestoreResult(false, plan.Route != "refused", true, backup.Folder, manifest.TreePath, plan.Route, plan.Refusal, safetyReason, planned,
                    Warnings: warnings.Count > 0 ? warnings : null);
            }

            if (plan.Route == "refused")
                return new PlcRestoreResult(false, false, false, backup.Folder, manifest.TreePath, plan.Route, plan.Refusal + " Nothing was restored.", safetyReason,
                    plan.Steps.Select(s => new PlcRestorePartResult(s.TreePath, s.Aspect, "NotRestored", s.Detail)).ToList(), Warnings: warnings.Count > 0 ? warnings : null);

            if (PlcLoginState() is true)
                return new PlcRestoreResult(false, false, false, backup.Folder, manifest.TreePath, plan.Route,
                    "The PLC project is logged in (XAE is in online mode). Log out in XAE, then retry. Nothing was restored.", safetyReason, []);

            var route = plan.Route;
            var results = new List<PlcRestorePartResult>();
            string? preRestore = null;
            bool? guidRestored = null;
            if (plan.Route == "native-import")
            {
                var imported = ImportNativeFromBackup(sysManager, backup, results, warnings);
                if (!imported)
                    return new PlcRestoreResult(false, false, false, backup.Folder, manifest.TreePath, plan.Route,
                        "The native file could not be imported; nothing else was restored.", safetyReason, results, Warnings: warnings.Count > 0 ? warnings : null);
                current = CurrentStates(sysManager, manifest);
                plan = PlcRestorePlanner.Plan(manifest, current.States, NativeImportRestoreProven);
                if (TryLookupTreeItem(sysManager, manifest.TreePath) is { } restoredItem && TryLocate(restoredItem) is { } location)
                {
                    var guid = PlcObjectFile.Find(location.FilePath, location.Names)?.Id;
                    guidRestored = manifest.Guid is null ? null : string.Equals(guid, manifest.Guid, StringComparison.OrdinalIgnoreCase);
                    if (guidRestored == false)
                        warnings.Add($"The object came back with the GUID {guid ?? "(none)"} instead of {manifest.Guid}; references by GUID and version-control history see a new object.");
                    if (location.FilePath.StartsWith(backup.Folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        // The project now uses a file inside the backup: pruning must never delete that folder.
                        var reason = $"The project uses '{location.FilePath}' (restored on {DateTime.Now:yyyy-MM-dd HH:mm}). Delete this folder by hand only after the object's file is in the project folder.";
                        try
                        {
                            BackupStore.Keep(backup.Folder, reason);
                            warnings.Add($"XAE keeps the imported file in the backup folder ('{location.FilePath}'). The backup is marked so that pruning never removes it. " +
                                         "Delete that folder by hand only after the object's file is in the project folder.");
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
                        {
                            warnings.Add($"XAE keeps the imported file in the backup folder ('{location.FilePath}'), and the backup could not be marked to survive pruning ({ex.Message}). " +
                                         "Move the object's file into the project before old backups are pruned.");
                        }
                    }
                }
            }
            else if (TryLookupTreeItem(sysManager, manifest.TreePath) is { } rootItem)
            {
                try
                {
                    preRestore = TakeBackup(rootItem, manifest.TreePath, "restore", aspect: null, sha256Before: null, TryLocate(rootItem), forDelete: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return new PlcRestoreResult(false, false, false, backup.Folder, manifest.TreePath, plan.Route,
                        $"The backup of the current state could not be written ({ex.Message}). Nothing was restored.", safetyReason, []);
                }
            }

            var stopped = false;
            foreach (var step in plan.Steps)
            {
                if (stopped)
                {
                    results.Add(new PlcRestorePartResult(step.TreePath, step.Aspect, "NotRestored", "not attempted: an earlier part of the object is in an unknown state"));
                    continue;
                }
                switch (step.Action)
                {
                    case "Unchanged":
                        results.Add(new PlcRestorePartResult(step.TreePath, step.Aspect, "Restored", "already equal to the backup"));
                        continue;
                    case "Missing" or "Refused":
                        results.Add(new PlcRestorePartResult(step.TreePath, step.Aspect, "NotRestored", step.Detail));
                        continue;
                }
                var part = manifest.Parts.First(p => p.TreePath.Equals(step.TreePath, StringComparison.OrdinalIgnoreCase));
                var (declaration, implementation) = backup.TextOf(part);
                var implementationAspect = step.Aspect == "implementation";
                var text = implementationAspect ? implementation : declaration;
                if (text is null)
                {
                    results.Add(new PlcRestorePartResult(step.TreePath, step.Aspect, "NotRestored", "the backup holds no text for it"));
                    continue;
                }
                var written = WriteCore(step.TreePath, implementationAspect, _ => text, new PlcCodeWriteOptions { Restore = true, SkipBackup = true }, safetyReason);
                var state = written.Succeeded && written.Verified ? "Restored"
                    : written.MayHaveApplied || written.Blocked || written.StoredState == "unknown" ? "Unknown"
                    : "NotRestored";
                results.Add(new PlcRestorePartResult(step.TreePath, step.Aspect, state, written.Error ?? (written.Warnings is { Count: > 0 } w ? string.Join(" | ", w) : null)));
                if (state == "Unknown")
                    stopped = true;
            }

            var succeeded = results.All(r => r.State == "Restored") && guidRestored != false;
            var applied = results.Any(r => r.State != "NotRestored" && r.Detail != "already equal to the backup") || route == "native-import";
            if (succeeded)
                Unblock(manifest.TreePath, descendants: true);
            return new PlcRestoreResult(applied, succeeded, false, backup.Folder, manifest.TreePath, route,
                succeeded ? null : "Not every part was restored; see Parts. " + (preRestore is not null ? $"The state before the restore is in '{preRestore}'." : ""),
                safetyReason, results, preRestore, guidRestored, warnings.Count > 0 ? warnings : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new PlcRestoreResult(true, false, false, backup.Folder, manifest.TreePath, "unknown", $"The restore failed: {UnwrapComMessage(ex)} Read the object before continuing.",
                safetyReason, [new PlcRestorePartResult(manifest.TreePath, "object", "Unknown", UnwrapComMessage(ex))], Warnings: warnings.Count > 0 ? warnings : null);
        }
        finally
        {
            writeLock?.Dispose();
        }
    }

    private (IReadOnlyList<PlcPartState> States, Dictionary<string, (string? Declaration, string? Implementation)> Texts) CurrentStates(object sysManager, PlcBackupManifest manifest)
    {
        var states = new List<PlcPartState>();
        var texts = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in manifest.Parts)
        {
            if (TryLookupTreeItem(sysManager, part.TreePath) is not { } item)
            {
                states.Add(new PlcPartState(part.TreePath, false, null, null, null));
                continue;
            }
            var declaration = ReadAspect(item, implementation: false);
            var implementation = ReadAspect(item, implementation: true);
            texts[part.TreePath] = (declaration, implementation);
            states.Add(new PlcPartState(part.TreePath, true,
                declaration is null ? null : PlcWriteProtocol.Hash(declaration),
                implementation is null ? null : PlcWriteProtocol.Hash(implementation),
                implementation is null ? null : GraphicalLanguage(implementation) ?? "ST"));
        }
        return (states, texts);
    }

    /// <summary>
    /// Brings a deleted object back by importing its native file from the backup (CreateChild 58, the native import)
    /// under its old parent. The file is staged under its own name in a new folder of the backup, so the backup's copy
    /// stays as it was.
    /// </summary>
    private bool ImportNativeFromBackup(object sysManager, PlcBackup backup, List<PlcRestorePartResult> results, List<string> warnings)
    {
        var manifest = backup.Manifest;
        var native = manifest.NativeFile!;
        var source = Path.Combine(backup.Folder, native.File);
        if (!File.Exists(source) || !PlcWriteProtocol.HashMatches(native.Sha256, PlcBackupStore.FileHash(source)))
        {
            results.Add(new PlcRestorePartResult(manifest.TreePath, "object", "NotRestored", $"the native file '{native.File}' is missing or was changed after the backup"));
            return false;
        }
        var stage = Path.Combine(backup.Folder, "restore-stage", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(stage);
        var staged = Path.Combine(stage, Path.GetFileName(native.File));
        File.Copy(source, staged);
        try
        {
            var parent = ComInvoke(sysManager, "LookupTreeItem", manifest.ParentTreePath!)!;
            _pendingSetterCalled = true;
            var imported = ComInvoke(parent, "CreateChild", null, 58, null, staged);
            RunningXaeShells.Release(imported);
            NoteTreeChange($"restored {manifest.TreePath} from a backup");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            var exists = TryLookupTreeItem(sysManager, manifest.TreePath) is not null;
            results.Add(new PlcRestorePartResult(manifest.TreePath, "object", exists ? "Unknown" : "NotRestored", $"the native import failed: {UnwrapComMessage(ex)}"));
            return false;
        }
        if (TryLookupTreeItem(sysManager, manifest.TreePath) is null)
        {
            results.Add(new PlcRestorePartResult(manifest.TreePath, "object", "NotRestored", "the native import returned, but the object does not resolve at its old tree path"));
            return false;
        }
        results.Add(new PlcRestorePartResult(manifest.TreePath, "object", "Restored", $"imported from {native.File}"));
        warnings.Add("The object was imported again: run save_project so the project file lists it.");
        return true;
    }
}
