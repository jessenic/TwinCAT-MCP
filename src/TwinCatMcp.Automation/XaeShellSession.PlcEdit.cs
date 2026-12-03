using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>
/// edit_plc_object: declaration and implementation of one object changed as one transaction (hardening plan,
/// section 2 step 12 and the amendment on multi-part restores). Both parts are checked before either is written,
/// one backup holds both, the declaration is written first, both are read back, an optional check or build looks
/// for new errors of the object, and on a failure both parts are written back with a state per part. A part that
/// cannot be written back blocks further writes to the object in this session.
/// </summary>
public sealed partial class XaeShellSession
{
    /// <summary>Objects whose rollback failed, with the refusal later writes get. Cleared by a fresh read or a successful restore.</summary>
    private readonly ConcurrentDictionary<string, string> _blockedObjects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test hook: true for a step name ("implementation", "restore-declaration", "restore-implementation") makes that step fail before it calls XAE.</summary>
    internal Func<string, bool>? FailEditStepForTests { get; set; }

    /// <summary>Test hook: sees every message snapshot edit_plc_object reads, with the moment it was read.</summary>
    internal Action<string, PlcIdeMessageSnapshot>? MessagesReadForTests { get; set; }

    private PlcIdeMessageSnapshot Observed(string moment, PlcIdeMessageSnapshot snapshot)
    {
        MessagesReadForTests?.Invoke(moment, snapshot);
        return snapshot;
    }

    /// <summary>The time between two reads of the messages after a check or build.</summary>
    internal static int MessageSettleMilliseconds { get; set; } = 500;

    /// <summary>How long a check or build may take to fill the Error List and the output panes after it returns.</summary>
    internal static int MessageDeadlineMilliseconds { get; set; } = 30000;

    /// <summary>The refusal for a write to <paramref name="treePath"/> (or to a part of a blocked object), or null.</summary>
    internal string? BlockedReason(string treePath)
    {
        foreach (var (path, reason) in _blockedObjects)
        {
            if (treePath.Equals(path, StringComparison.OrdinalIgnoreCase) || treePath.StartsWith(path + "^", StringComparison.OrdinalIgnoreCase))
                return reason;
        }
        return null;
    }

    private void Block(string treePath, string reason) => _blockedObjects[treePath] = reason;

    private void Unblock(string treePath, bool descendants)
    {
        _blockedObjects.TryRemove(treePath, out _);
        if (!descendants)
            return;
        foreach (var path in _blockedObjects.Keys.Where(k => k.StartsWith(treePath + "^", StringComparison.OrdinalIgnoreCase)).ToList())
            _blockedObjects.TryRemove(path, out _);
    }

    private void FaultForTests(string step)
    {
        if (FailEditStepForTests?.Invoke(step) == true)
            throw new InvalidOperationException($"Injected failure before the step '{step}' (test hook).");
    }

    /// <summary>Where the transaction is; read when a dialog stops it.</summary>
    private sealed class EditProgress
    {
        public volatile bool DeclarationStarted;
        public volatile bool ImplementationStarted;
        public volatile bool RollbackStarted;
        public volatile string? BackupPath;
        public volatile string? Step;
    }

    public async Task<PlcEditResult> EditPlcObjectAsync(string treePath, PlcEditRequest request, string safetyReason, CancellationToken ct)
    {
        if (request.Declaration is null && request.Implementation is null)
            throw new ArgumentException("Give a new declaration, a new implementation or network operations.");
        var progress = new EditProgress();
        try
        {
            return await RunWatchingDialogsAsync(() => EditCore(treePath, request, safetyReason, progress), $"the edit of '{treePath}'", ct);
        }
        catch (XaeDialogBlockedException blocked)
        {
            // The IDE thread is still inside the call. Every part that was being written may hold either text.
            var parts = new List<PlcRestorePartResult>();
            if (progress.DeclarationStarted)
                parts.Add(new PlcRestorePartResult(treePath, "declaration", "Unknown", $"XAE shows the dialog '{blocked.Title}'"));
            if (progress.ImplementationStarted)
                parts.Add(new PlcRestorePartResult(treePath, "implementation", "Unknown", $"XAE shows the dialog '{blocked.Title}'"));
            var written = !request.DryRun && (progress.DeclarationStarted || progress.ImplementationStarted);
            if (written)
                Block(treePath, BlockText(treePath, progress.BackupPath, $"XAE showed the dialog '{blocked.Title}' during {progress.Step ?? "the edit"}"));
            return new PlcEditResult(Applied: written, Succeeded: false, request.DryRun, treePath, safetyReason, blocked.Message,
                BackupPath: progress.BackupPath, RolledBack: progress.RollbackStarted, Rollback: parts.Count > 0 ? parts : null, ObjectBlocked: written,
                Blocked: true, BlockingDialog: blocked.Title);
        }
    }

    private static string BlockText(string treePath, string? backup, string why)
        => $"'{treePath}' is blocked for writes in this session: {why}, and the edit could not be rolled back completely. " +
           (backup is not null ? $"Run restore_plc_object_backup with '{backup}' (dry run first), or read the object with read_plc_object_code to see its state and edit from there. "
                               : "Read the object with read_plc_object_code to see its state and edit from there. ") +
           "Nothing was written.";

    private PlcEditResult EditCore(string treePath, PlcEditRequest request, string safetyReason, EditProgress progress)
    {
        _pendingSetterCalled = false;
        _pendingBackupPath = null;
        var warnings = new List<string>();

        PlcEditResult Refused(string error, PlcCodeWriteResult? declaration = null, PlcCodeWriteResult? implementation = null, bool conflict = false, string? currentHash = null) =>
            new(Applied: false, Succeeded: false, request.DryRun, treePath, safetyReason, error, declaration, implementation,
                Conflict: conflict, CurrentHash: currentHash, Warnings: warnings.Count > 0 ? warnings : null);

        if (!request.DryRun && BlockedReason(treePath) is { } blockedBy)
            return Refused(blockedBy);

        IDisposable? writeLock = null;
        if (!request.DryRun)
        {
            writeLock = AcquireWriteLock(warnings, out var busy);
            if (busy is not null)
                return Refused(busy);
        }
        try
        {
            var sysManager = GetOrCreateSysManager();
            var item = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
            var declarationBefore = ReadAspect(item, implementation: false);
            var implementationBefore = ReadAspect(item, implementation: true);

            // ---- 1. both parts checked before either is written (hashes, format, rules, removals) ----
            progress.Step = "the checks";
            var declarationOptions = new PlcCodeWriteOptions(DryRun: true) { ExpectedHash = request.ExpectedDeclarationHash };
            var implementationOptions = new PlcCodeWriteOptions(DryRun: true, AllowRemoval: request.AllowRemoval, Scope: request.Scope)
            {
                ConfirmedRemovals = request.ConfirmedRemovals,
                ExpectedHash = request.ExpectedImplementationHash,
                Precondition = request.ImplementationPrecondition,
                // The implementation is checked against the declaration it will have: the new one is written first.
                DeclarationForChecks = request.Declaration,
            };
            var declarationCheck = request.Declaration is { } newDeclaration
                ? WriteLocked(treePath, implementation: false, _ => newDeclaration, declarationOptions, safetyReason, [])
                : null;
            var implementationCheck = request.Implementation is { } makeBody
                ? WriteLocked(treePath, implementation: true, makeBody, implementationOptions, safetyReason, [])
                : null;
            foreach (var check in new[] { declarationCheck, implementationCheck })
            {
                if (check is { Conflict: true })
                    return Refused(check.Error!, declarationCheck, implementationCheck, conflict: true, check.CurrentHash);
            }
            if (declarationCheck is { Succeeded: false } || implementationCheck is { Succeeded: false })
            {
                var reasons = new[] { (declarationCheck, "declaration"), (implementationCheck, "implementation") }
                    .Where(p => p.Item1 is { Succeeded: false }).Select(p => $"{p.Item2}: {p.Item1!.Error}");
                return Refused("The edit was refused before anything was written. " + string.Join(" | ", reasons), declarationCheck, implementationCheck);
            }

            if (request.DryRun)
                return new PlcEditResult(Applied: false, Succeeded: true, DryRun: true, treePath, safetyReason, Error: null, declarationCheck, implementationCheck,
                    DeclarationHash: declarationBefore is null ? null : PlcWriteProtocol.Hash(declarationBefore),
                    ImplementationHash: implementationBefore is null ? null : PlcWriteProtocol.Hash(implementationBefore),
                    Persistence: request.Verify == PlcVerifyMode.Build
                        ? "Dry run: nothing was written. With verify=build the build saves the project first, also when the edit is rolled back afterwards."
                        : "Dry run: nothing was written.",
                    Warnings: warnings.Count > 0 ? warnings : null);

            if (PlcLoginState() is true)
                return Refused("The PLC project is logged in (XAE is in online mode). A code write now would be an online change. Log out in XAE, then retry. Nothing was written.");

            // ---- 2. the baseline of compiler messages ----
            var location = TryLocate(item);
            var objectNames = new List<string> { location?.Names[0] ?? treePath.Split('^')[^1] };
            IReadOnlyList<PlcIdeMessage>? baseline = null;
            string? baselineKind = null;
            var baselineComplete = true;
            var problems = new List<string>();
            if (request.Verify != PlcVerifyMode.None)
            {
                // Both modes compare with a check before the write: the messages XAE happened to show before (an old
                // build, or nothing) would make the object's old errors look new. A check and a build give the same
                // compiler lines for one PLC project (measured on 4024 and 4026). The check covers only the object's
                // PLC project and a build covers the solution, so messages of other PLC projects never count as the
                // object's (PlcEditTransaction.BelongsTo with the PLC project folder).
                progress.Step = "the check before the write";
                var beforeRun = Observed("baseline: before the check", ReadPlcMessages(problems));
                var baselineVerdict = RunCheckAllObjects(treePath);
                var (afterRun, complete) = SettledMessages(beforeRun, baselineVerdict, problems);
                Observed($"baseline: after the check (verdict {baselineVerdict}, complete {complete})", afterRun);
                baseline = PlcEditTransaction.RunMessages(beforeRun, afterRun);
                baselineComplete = complete;
                baselineKind = "a check before the write";
            }

            // ---- 3. one backup of the object and all its parts ----
            string backup;
            try
            {
                var aspects = string.Join(" and ", new[] { request.Declaration is null ? null : "declaration", request.Implementation is null ? null : "implementation" }.OfType<string>());
                backup = TakeBackup(item, treePath, "edit", aspects, implementationBefore is null ? declarationBefore is null ? null : PlcWriteProtocol.Hash(declarationBefore) : PlcWriteProtocol.Hash(implementationBefore),
                    location, forDelete: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return Refused($"The backup before the edit could not be written ({ex.Message}). Nothing was written.");
            }
            _pendingBackupPath = backup;
            progress.BackupPath = backup;

            // ---- 4. the declaration first, then the implementation ----
            // Each write expects the text the checks of step 1 saw: a change made in XAE since then (during the check
            // of step 2, for example) is a conflict, and that part is not written.
            PlcCodeWriteResult? declarationWrite = null, implementationWrite = null;
            var implementationExpected = request.ExpectedImplementationHash ?? (implementationBefore is null ? null : PlcWriteProtocol.Hash(implementationBefore));
            string? implementationAtDeclaration = null;
            if (request.Declaration is { } declarationText)
            {
                progress.Step = "the declaration write";
                progress.DeclarationStarted = true;
                if (request.Implementation is not null)
                    implementationAtDeclaration = ReadImplementationNow(sysManager, treePath);
                declarationWrite = WriteStep("declaration", () => WriteLocked(treePath, implementation: false, _ => declarationText,
                    new PlcCodeWriteOptions
                    {
                        ExpectedHash = request.ExpectedDeclarationHash ?? (declarationBefore is null ? null : PlcWriteProtocol.Hash(declarationBefore)),
                        SkipBackup = true,
                    }, safetyReason, []));
            }
            if (request.Implementation is { } bodyFrom && declarationWrite is not { Succeeded: false })
            {
                progress.Step = "the implementation write";
                progress.ImplementationStarted = true;
                // XAE reloads the POU when the declaration is written and may store the implementation anew: a new SFC
                // chart gets the variable name of the transition XAE made with it. A change between the read just before
                // the declaration write and the read just after it is that reaction (the write lock keeps the server's
                // other writes out), so the implementation is written on the stored body and the change is reported.
                if (declarationWrite is { Succeeded: true } && implementationAtDeclaration is not null
                    && PlcWriteProtocol.Hash(implementationAtDeclaration) == implementationExpected
                    && ReadImplementationNow(sysManager, treePath) is { } reloaded && PlcWriteProtocol.Hash(reloaded) != implementationExpected)
                {
                    implementationExpected = PlcWriteProtocol.Hash(reloaded);
                    warnings.Add("XAE stored the implementation anew when the declaration was written (it reloads the POU); the implementation was written on the body XAE stored.");
                }
                implementationWrite = WriteStep("implementation", () => WriteLocked(treePath, implementation: true, bodyFrom,
                    new PlcCodeWriteOptions(AllowRemoval: request.AllowRemoval, Scope: request.Scope)
                    {
                        ConfirmedRemovals = request.ConfirmedRemovals,
                        ExpectedHash = implementationExpected,
                        Precondition = request.ImplementationPrecondition,
                        SkipBackup = true,
                    }, safetyReason, []));
            }
            var writes = new[] { declarationWrite, implementationWrite }.OfType<PlcCodeWriteResult>().ToList();
            var writeFailed = writes.Any(w => !w.Succeeded) || (request.Implementation is not null && implementationWrite is null);
            var dialog = writes.FirstOrDefault(w => w.Blocked);
            if (request.Implementation is not null && implementationWrite is null)
                warnings.Add("The implementation was not written, because the declaration write failed.");

            // ---- 5. the check or build ----
            PlcEditVerification? verification = null;
            if (request.Verify != PlcVerifyMode.None)
            {
                if (writeFailed || dialog is not null)
                    verification = new PlcEditVerification(Mode(request.Verify), Ran: false, Passed: null, CompilerVerdict: null, baselineKind, [], [], Saved: false,
                        Note: "Not run: a write failed.");
                else
                {
                    progress.Step = request.Verify == PlcVerifyMode.Build ? "the build" : "the check";
                    verification = Verify(treePath, request.Verify, baseline!, baselineKind!, baselineComplete, objectNames, location?.FilePath, problems);
                }
            }
            var newErrors = verification?.NewErrors.Count ?? 0;

            // ---- 6. rollback ----
            List<PlcRestorePartResult>? rollback = null;
            var objectBlocked = false;
            if (dialog is not null)
            {
                // The IDE waits for a dialog: nothing more can be written or read until somebody answers it.
                rollback = [.. writes.Select(w => new PlcRestorePartResult(treePath, w == declarationWrite ? "declaration" : "implementation", "Unknown",
                    $"XAE shows the dialog '{dialog.BlockingDialog}'"))];
                objectBlocked = true;
                Block(treePath, BlockText(treePath, backup, $"XAE showed the dialog '{dialog.BlockingDialog}' during the edit"));
            }
            else if (request.RollbackOnError && (writeFailed || newErrors > 0))
            {
                progress.Step = "the rollback";
                progress.RollbackStarted = true;
                rollback = [];
                // Only a part the edit wrote (or may have written) is put back, and only while it holds what the
                // write left: a part a write refused (a conflict, a check) was not touched, and text that changed
                // after the write is somebody else's and is not overwritten.
                if (implementationWrite is not null)
                    rollback.Add(RollbackPart(sysManager, treePath, implementation: true, implementationBefore!, implementationWrite, implementationCheck, safetyReason));
                if (declarationWrite is not null)
                    rollback.Add(RollbackPart(sysManager, treePath, implementation: false, declarationBefore!, declarationWrite, declarationCheck, safetyReason));
                if (rollback.Any(p => p.State is not ("Restored" or "NotWritten")))
                {
                    objectBlocked = true;
                    Block(treePath, BlockText(treePath, backup,
                        "a rollback left " + string.Join(", ", rollback.Where(p => p.State is not ("Restored" or "NotWritten")).Select(p => $"the {p.Aspect} {p.State}"))));
                }
            }

            // ---- 7. both parts read back ----
            progress.Step = "the read-back";
            string? declarationAfter = null, implementationAfter = null;
            if (dialog is null)
            {
                try
                {
                    var fresh = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
                    declarationAfter = ReadAspect(fresh, implementation: false);
                    implementationAfter = ReadAspect(fresh, implementation: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
                {
                    warnings.Add($"The object could not be read back at the end: {UnwrapComMessage(ex)}");
                }
            }
            var declarationHash = declarationAfter is null ? null : PlcWriteProtocol.Hash(declarationAfter);
            var implementationHash = implementationAfter is null ? null : PlcWriteProtocol.Hash(implementationAfter);
            var changed = dialog is not null
                || (declarationAfter is not null && declarationBefore is not null && declarationHash != PlcWriteProtocol.Hash(declarationBefore))
                || (implementationAfter is not null && implementationBefore is not null && implementationHash != PlcWriteProtocol.Hash(implementationBefore));
            if (rollback is null && !writeFailed)
            {
                // Without a rollback the read-back must be what was written.
                if (declarationWrite is { Sha256After: { } d } && declarationHash is not null && d != declarationHash)
                    warnings.Add("The declaration read at the end differs from the one the write verified.");
                if (implementationWrite is { Sha256After: { } i } && implementationHash is not null && i != implementationHash)
                    warnings.Add("The implementation read at the end differs from the one the write verified.");
            }

            // ---- 8. errors, persistence, save ----
            var rolledBack = rollback is not null && dialog is null;
            var errors = new List<string>();
            if (dialog is not null)
                errors.Add(dialog.Error ?? $"XAE shows the dialog '{dialog.BlockingDialog}'.");
            else if (writeFailed)
                errors.Add("The edit failed: " + string.Join(" | ", new[] { (declarationWrite, "declaration"), (implementationWrite, "implementation") }
                    .Where(p => p.Item1 is { Succeeded: false }).Select(p => $"{p.Item2}: {p.Item1!.Error}")));
            if (!writeFailed && dialog is null && verification is { Ran: false, Note: { } notRun })
                errors.Add(notRun + " The edit was kept; run check_plc_objects or build_project before relying on it.");
            if (verification is { Ran: true, Passed: null } unsure)
                errors.Add($"The {Mode(request.Verify)} could not tell whether the edit added errors to the object. {unsure.Note} " +
                           (unsure.PossiblyPreExistingErrors is { Count: > 0 } old
                               ? $"Errors of the object that may be old: {string.Join(" | ", old.Take(5).Select(e => e.Description))}{(old.Count > 5 ? " ..." : "")}. "
                               : "") +
                           "The edit was kept; look at the object's errors in XAE or run check_plc_objects before relying on it.");
            if (newErrors > 0)
                errors.Add($"The {Mode(request.Verify)} found {newErrors} new error(s) in the object: " +
                           string.Join(" | ", verification!.NewErrors.Take(5).Select(e => e.Description)) + (newErrors > 5 ? " ..." : ""));
            if (rolledBack)
                errors.Add(objectBlocked
                    ? "The rollback did not restore every part (see Rollback); further writes to the object are refused in this session."
                    : rollback!.Any(p => p.State == "NotWritten")
                        ? "The edit was rolled back: every part it wrote holds the text from before, and a part it did not write was left as it is."
                        : "The edit was rolled back: both parts hold the text from before.");
            else if (!request.RollbackOnError && (writeFailed || newErrors > 0))
                errors.Add($"rollbackOnError=false: the object keeps what was written. The text from before is in '{backup}'.");
            if (verification is { Ran: true, Passed: true, CompilerVerdict: false })
                warnings.Add($"The {Mode(request.Verify)} reported errors, but none of the new ones belongs to the object" +
                             (verification.OtherNewErrors.Count > 0 ? $" ({verification.OtherNewErrors.Count} new error(s) elsewhere, see Verification.OtherNewErrors)." : "."));

            var persistence = PlcEditTransaction.PersistenceNote(verification is { Ran: true } ? request.Verify : PlcVerifyMode.None, rolledBack);
            AutomationOperationResult? save = null;
            if (request.Save)
            {
                progress.Step = "the save";
                save = objectBlocked
                    ? new AutomationOperationResult(Applied: false, Succeeded: false,
                        "Not saved: a part of the object is in an unknown or unrestored state. Restore or read it first, then run save_project.", safetyReason, Detail: null)
                    : SaveAllCore(safetyReason);
                persistence += save.Succeeded ? " save=true: the project was saved and checked." : " save=true: the save did not succeed; see Save.";
            }

            var succeeded = errors.Count == 0 && (save is null || save.Succeeded);
            var outcome = dialog is not null ? "blocked by a dialog"
                : rolledBack ? objectBlocked ? "rollback incomplete" : "rolled back"
                : succeeded ? "verified" : writeFailed ? "write failed" : newErrors > 0 ? "new errors kept"
                : verification is { Passed: null } ? "kept, not verified" : "not saved";
            BackupStore.Complete(backup, implementationHash ?? declarationHash, outcome);

            return new PlcEditResult(Applied: changed, succeeded, DryRun: false, treePath, safetyReason,
                errors.Count > 0 ? string.Join(" ", errors) : save is { Succeeded: false } ? save.Error : null,
                declarationWrite, implementationWrite, declarationHash, implementationHash, backup, verification, rolledBack, rollback,
                objectBlocked, persistence, save, Blocked: dialog is not null, BlockingDialog: dialog?.BlockingDialog,
                Warnings: warnings.Count > 0 ? warnings : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            var written = progress.DeclarationStarted || progress.ImplementationStarted;
            if (written)
                Block(treePath, BlockText(treePath, progress.BackupPath, $"the edit failed during {progress.Step} ({UnwrapComMessage(ex)})"));
            if (progress.BackupPath is { } folder)
                BackupStore.Complete(folder, null, $"edit failed: {UnwrapComMessage(ex)}");
            return new PlcEditResult(Applied: written, Succeeded: false, request.DryRun, treePath, safetyReason,
                $"The edit failed during {progress.Step ?? "the start"}: {UnwrapComMessage(ex)}" + (written ? " Read the object before continuing." : ""),
                BackupPath: progress.BackupPath, ObjectBlocked: written, Warnings: warnings.Count > 0 ? warnings : null);
        }
        finally
        {
            writeLock?.Dispose();
        }

        PlcCodeWriteResult WriteStep(string step, Func<PlcCodeWriteResult> write)
        {
            try
            {
                FaultForTests(step);
            }
            catch (InvalidOperationException ex)
            {
                return new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, safetyReason, ex.Message);
            }
            return write();
        }
    }

    private static string Mode(PlcVerifyMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>The implementation as XAE holds it now, or null when it cannot be read (the write then checks the hash as before).</summary>
    private static string? ReadImplementationNow(object sysManager, string treePath)
    {
        try
        {
            return ReadAspect(ComInvoke(sysManager, "LookupTreeItem", treePath)!, implementation: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes one part's text from before back (exact text, read back) and says what it holds now: "Restored",
    /// "NotWritten" (the edit's write never touched it, so it is left alone), "NotRestored" (it holds other text,
    /// also text that changed after the write and is not overwritten) or "Unknown" (it could not be read).
    /// </summary>
    private PlcRestorePartResult RollbackPart(object sysManager, string treePath, bool implementation, string before, PlcCodeWriteResult write,
        PlcCodeWriteResult? check, string safetyReason)
    {
        var aspect = implementation ? "implementation" : "declaration";
        var hashBefore = PlcWriteProtocol.Hash(before);
        if (!PlcEditTransaction.WriteTouched(write.Applied, write.MayHaveApplied, write.Blocked))
            return new PlcRestorePartResult(treePath, aspect, "NotWritten", "the write did not change it (" + (write.Conflict ? "a conflict" : "refused") + "); left as it is");
        // What the write left: the hash read back after it, or (when it could not be read) the text it asked for.
        var left = write.Sha256After ?? check?.Sha256After;
        try
        {
            var now = ReadAspect(ComInvoke(sysManager, "LookupTreeItem", treePath)!, implementation);
            var nowHash = now is null ? null : PlcWriteProtocol.Hash(now);
            if (nowHash == hashBefore)
                return new PlcRestorePartResult(treePath, aspect, "Restored", "already holds the text from before");
            if (!PlcEditTransaction.MayRollBack(nowHash, left))
                return new PlcRestorePartResult(treePath, aspect, "NotRestored",
                    $"it holds text that neither the edit nor the state before wrote (changed in XAE after the write?); it was not overwritten. Current hash {nowHash?[..Math.Min(16, nowHash.Length)] ?? "(none)"}");
            FaultForTests("restore-" + aspect);
            var written = WriteLocked(treePath, implementation, _ => before, new PlcCodeWriteOptions { Restore = true, SkipBackup = true, ExpectedHash = nowHash }, safetyReason, []);
            var state = written.Succeeded && written.Verified ? "Restored"
                : written.MayHaveApplied || written.Blocked || written.StoredState == "unknown" ? "Unknown"
                : "NotRestored";
            return new PlcRestorePartResult(treePath, aspect, state, state == "Restored" ? "written back and read back" : written.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            try
            {
                var now = ReadAspect(ComInvoke(sysManager, "LookupTreeItem", treePath)!, implementation);
                var state = now is not null && PlcWriteProtocol.Hash(now) == hashBefore ? "Restored" : "NotRestored";
                return new PlcRestorePartResult(treePath, aspect, state, $"the write-back failed ({UnwrapComMessage(ex)}); read back: {(state == "Restored" ? "the text from before" : "other text")}");
            }
            catch (Exception readEx) when (readEx is not OperationCanceledException and not XaeDialogBlockedException)
            {
                return new PlcRestorePartResult(treePath, aspect, "Unknown", $"the write-back failed ({UnwrapComMessage(ex)}) and the part could not be read ({UnwrapComMessage(readEx)})");
            }
        }
    }

    // ---- verification ---------------------------------------------------------------------------------------

    private PlcEditVerification Verify(string treePath, PlcVerifyMode mode, IReadOnlyList<PlcIdeMessage> baseline, string baselineKind, bool baselineComplete,
        IReadOnlyList<string> objectNames, string? objectFile, List<string> problems)
    {
        var beforeRun = Observed($"verify: before the {Mode(mode)}", ReadPlcMessages(problems));
        bool? verdict;
        try
        {
            if (mode == PlcVerifyMode.Check)
                verdict = RunCheckAllObjects(treePath);
            else
                verdict = RunBuildOperation(build: true, configuration: null).Succeeded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            // Nothing is known about the code: no rollback is made on this, and the caller is told.
            return new PlcEditVerification(Mode(mode), Ran: false, Passed: null, CompilerVerdict: null, baselineKind, [], [],
                Saved: mode == PlcVerifyMode.Build, $"The {Mode(mode)} could not run: {UnwrapComMessage(ex)}", problems.Count > 0 ? problems.Distinct().ToList() : null);
        }
        var (afterRun, complete) = SettledMessages(beforeRun, verdict, problems);
        Observed($"verify: after the {Mode(mode)} (verdict {verdict}, complete {complete})", afterRun);
        var run = PlcEditTransaction.RunMessages(beforeRun, afterRun);
        return PlcEditTransaction.Assess(mode, verdict, baselineKind, baseline, baselineComplete, run, complete, objectNames, objectFile, problems,
            PlcEditTransaction.PlcProjectDirectoryOf(objectFile));
    }

    /// <summary>CheckAllObjects on the PLC project the object belongs to. It compiles without saving (measured).</summary>
    private bool RunCheckAllObjects(string treePath)
    {
        var (projectPath, _) = SplitPlcProjectPath(treePath);
        return WithItem(projectPath, item => Convert.ToBoolean(CCall(item, "Plc.CheckAllObjects")));
    }

    /// <summary>
    /// Reads the messages of a run until they are complete (<see cref="PlcEditTransaction.RunComplete"/>) and two reads
    /// in a row are the same, or until <see cref="MessageDeadlineMilliseconds"/> passed. On 4024 the output of
    /// CheckAllObjects reaches the Build pane after the call returned (measured), so a fixed wait is not enough.
    /// </summary>
    private (PlcIdeMessageSnapshot Snapshot, bool Complete) SettledMessages(PlcIdeMessageSnapshot beforeRun, bool? verdict, List<string> problems)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var current = ReadPlcMessages(problems);
        while (true)
        {
            var complete = PlcEditTransaction.RunComplete(beforeRun, current, verdict);
            if (clock.ElapsedMilliseconds >= MessageDeadlineMilliseconds)
                return (current, complete);
            // Nothing readable at all: waiting does not help.
            if (current.Panes.Count == 0 && current.ErrorList.Count == 0 && problems.Count > 0)
                return (current, complete);
            Thread.Sleep(MessageSettleMilliseconds);
            var next = ReadPlcMessages(problems);
            if (complete && Size(next) == Size(current))
                return (next, true);
            current = next;
        }

        static long Size(PlcIdeMessageSnapshot s) => s.ErrorList.Count + s.Panes.Values.Sum(t => (long)t.Length);
    }

    /// <summary>The Error List and the text of every output pane. A part that cannot be read goes to <paramref name="problems"/>.</summary>
    private PlcIdeMessageSnapshot ReadPlcMessages(List<string> problems)
    {
        var errors = ReadErrorList();
        var panes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_dte is not { } dte)
            return new PlcIdeMessageSnapshot(errors, panes, problems);
        try
        {
            const string vsWindowKindOutput = "{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}";
            dynamic output = RetryIfComBusy(() => (object)dte.Windows.Item(vsWindowKindOutput).Object);
            dynamic list = RetryIfComBusy(() => (object)output.OutputWindowPanes);
            var count = RetryIfComBusy(() => (int)list.Count);
            string? firstFailure = null;
            for (var i = 1; i <= count; i++)
            {
                var index = i;
                string? name = null;
                try
                {
                    dynamic pane = RetryIfComBusy(() => (object)list.Item(index));
                    name = RetryIfComBusy(() => (string)pane.Name);
                    var text = RetryIfComBusy(() =>
                    {
                        dynamic document = pane.TextDocument;
                        return (string)document.StartPoint.CreateEditPoint().GetText(document.EndPoint);
                    });
                    panes[name] = text;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A pane that never had text has no document yet (seen on 4026): only a failure of every pane is a problem.
                    firstFailure ??= $"{name ?? index.ToString(System.Globalization.CultureInfo.InvariantCulture)}: {UnwrapComMessage(ex)}";
                }
            }
            if (count > 0 && panes.Count == 0 && firstFailure is not null)
                problems.Add("No output pane could be read (" + firstFailure + ").");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read the output window.");
            problems.Add("Output window: " + UnwrapComMessage(ex));
        }
        return new PlcIdeMessageSnapshot(errors, panes, problems);
    }
}
