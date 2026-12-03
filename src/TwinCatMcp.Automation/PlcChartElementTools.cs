using System.ComponentModel;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>
/// edit_cfc_elements and edit_sfc_chart: semantic edits of a CFC body (<see cref="CfcEditor"/>) and of an SFC chart
/// (<see cref="SfcEditor"/>), written through the same verified pipeline as every other graphical write: hash
/// precondition, format rules on the stored and the new body, removal guard, backup, read-back, audit, dry run with
/// the view diff. The model is edit_plc_network_elements.
/// </summary>
[McpServerToolType]
public static class PlcChartElementTools
{
    internal const string CfcOperationsNote =
        "Operations (elements by Id from read_plc_object_code listElements=true, CfcElements; or @n for the element that operation n of this call added, 1-based): " +
        "cfc_add_box (boxType: an operator, a function or function block of the project, a standard block TON, TOF, TP, R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD, " +
        "or a library type with inputPins and outputPins, reported in Unchecked; instance for a function block, which must be declared; optional inputCount for " +
        "AND, OR, XOR, ADD, MUL, MAX, MIN, MUX; optional enEno); cfc_add_input (text, optional destElementId and destPin to connect it); " +
        "cfc_add_output (text, optional sourceElementId and sourcePin, negated, setReset); cfc_connect (sourceElementId + sourcePin, destElementId + destPin; " +
        "an input takes one connection); cfc_disconnect (connectionId, or destElementId + destPin); cfc_delete_element (elementId; its connections go too; " +
        "a label that a jump uses is refused); cfc_set_pin (elementId + pin + output, negated and/or setReset; set/reset only on output elements); " +
        "cfc_set_text (elementId + text: the variable of an input or output, the instance of a box, a label, a comment); cfc_move (elementId + x + y); " +
        "cfc_set_execution_order (elementId + order, or byDataFlow=true: sources before what they feed; labels, jumps and returns stay); " +
        "cfc_clean (confirm=true, alone in its call: removes connections whose pins do not exist). " +
        "The server allocates Ids (above the largest one) and positions (inputs left of the box at the pin's row, outputs to its right, new boxes below the lowest row). " +
        "The execution order is the position in the element list; inputs and comments do not run. ";

    [McpServerTool, Description("Changes a CFC body by meaning instead of by XML: add a box, an input or an output, connect or disconnect pins, delete an element, " +
        "negate a pin or make an output set or reset, change a text, move an element, change the execution order, or remove dangling connections. " +
        "Operations run in order on the current body. " + CfcOperationsNote +
        "The result is checked against the CFC rules (unique Ids, connections to existing pins, one connection per input, box texts, TypeList, bounds); " +
        "a rule the edit breaks that the stored body did not break is refused, and what the stored body already breaks is a warning. " +
        "The write goes through the same verified path as write_plc_object_implementation (expectedBodyHash, removal guard, backup with BackupPath, read-back, file check). " +
        "Removing elements or connections needs allowRemoval with RemovalCount from a dry run. Notes lists each change; NewElementIds the Ids of added elements. " +
        "A dry run returns Diff (the view before and after), Counts, Repairs and Removals, and writes nothing. Run save_project afterwards and build_project to check. " +
        "For a box whose instance is not declared yet, use edit_plc_object with the new declaration and cfcOperations in one transaction. " +
        "Not gated by the safety toggles; recorded to the audit log.")]
    public static async Task<string> EditCfcElements(
        XaeShellSession session,
        SafetyGate safety,
        PlcProjectIndex index,
        [Description("Tree path of the POU, action or method with the CFC body.")] string treePath,
        [Description("The operations, applied in order (at most 50).")] CfcElementOperation[] operations,
        [Description("Body.BodyHash from the read. If the body changed since, nothing is written and the result is Conflict=true. Recommended.")] string? expectedBodyHash = null,
        [Description("Run every check and return Notes, Diff and Counts without writing. Default false.")] bool dryRun = false,
        [Description("The number of removals the edit may make (elements and connections), as RemovalCount from a dry run. Omit when nothing is to be removed.")] int? allowRemoval = null,
        [Description("If the read-back differs from what was written, write the body from before back. Default false.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var ops = CfcEditor.Normalize(operations);
        var decision = safety.CheckAutomationOperation("EditCfcElements",
            $"{treePath}: {string.Join(", ", ops.Select(o => o.Operation).Distinct())}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var declarations = await PlcSymbolContexts.DeclarationsAsync(session, treePath, null, cancellationToken);
        var symbols = PlcSymbolContexts.ForDeclarations(declarations, index);
        var declaration = JoinDeclarations(declarations);
        CfcEditResult? edit = null;
        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, body =>
        {
            edit = ApplyCfc(treePath, body, ops, symbols, declaration);
            return edit.Body;
        }, new PlcCodeWriteOptions(dryRun, AllowRemoval: allowRemoval)
        {
            ExpectedHash = expectedBodyHash,
            RestoreOnMismatch = restoreOnMismatch,
        }, decision.Reason, cancellationToken);
        AutomationTools.AuditOutcome(safety, "EditCfcElements", treePath, dryRun, result);

        var shaped = AutomationTools.PreviousToFile(result, treePath, "implementation", toFile: true);
        return Serialize(new
        {
            shaped.Applied, shaped.Succeeded, shaped.TreePath, Operations = ops.Select(o => o.Operation).ToList(), shaped.SafetyReason, shaped.Error,
            Notes = edit?.Notes, Unchecked = edit?.Unchecked is { Count: > 0 } u ? u : null,
            NewElementIds = edit?.NewElementIds is { Count: > 0 } n ? n : null,
            shaped.Conflict, shaped.CurrentHash, shaped.CurrentView, shaped.Blocked, shaped.BlockingDialog, shaped.MayHaveApplied,
            shaped.Verified, shaped.StoredState, shaped.StoredLength, shaped.OnDisk, shaped.File, shaped.Attempts, shaped.Warnings,
            shaped.Repairs, shaped.Removals, shaped.RemovalCount,
            shaped.Sha256Before, shaped.Sha256After, shaped.Changed, shaped.Diff, shaped.Counts, shaped.XmlChangedOutsideView, shaped.ChangedOutsideView,
            shaped.StoredDiff, shaped.RestoreState, shaped.BackupPath, shaped.OpenEditors, shaped.PreviousTextFile,
            shaped.PreviousText,
        });
    }

    internal const string SfcOperationsNote =
        "Operations (steps by name in step, other elements by elementId from read_plc_object_code listElements=true, SfcElements): " +
        "sfc_rename_step (step + newName; jumps to it follow); sfc_delete_step (step + confirmRemovals=true: the step goes with the transition next to it and its " +
        "action associations; refused for the initial step, a step a jump goes to, or the last pair of a branch); " +
        "sfc_add_step_transition (step or elementId of the element to insert after + newName + condition: after a step a transition then the step, after a transition the step then a transition); " +
        "sfc_set_transition (step: the transition after it, or elementId + condition); sfc_add_branch (kind alternative: after a step, branches = the conditions of the new " +
        "transitions, the transition after the step becomes the first branch; kind parallel: after a transition, branches = the names of the new steps, the step after it becomes the first branch); " +
        "sfc_add_jump (step or elementId of the last transition of a sequence + target); sfc_set_action_association (step + action + qualifier N, R, S, L, D, P, SD, DS, SL, P0, P1 " +
        "+ time for the timed ones; remove=true with confirmRemovals=true removes it); sfc_set_initial_step (step). " +
        "Removals are confirmed per operation (confirmRemovals=true) or for the whole call with allowRemoval = RemovalCount from a dry run, as in the other edit tools. " +
        "References lists places in the POU's code that name a renamed or deleted step (Step.x, Step.t); they are not changed. ";

    [McpServerTool, Description("Changes an SFC chart by meaning instead of by XML: rename, add or delete a step with its transition, change a transition condition, " +
        "add an alternative or parallel branch, add a jump, add, change or remove an action association, or choose the initial step. " +
        "Operations run in order on the current chart. " + SfcOperationsNote +
        "The result is checked against the chart rules (one initial step, unique step names, steps and transitions alternate, branch shapes, jump targets, " +
        "non-empty conditions, known qualifiers) and the archive rules (Ids, IdParent, list typing, TypeList); a rule the edit breaks that the stored chart " +
        "did not break is refused. Changes XAE refuses or turns into other logic in its own tests are refused with the reason (see docs/AUTOMATION.md). " +
        "The write goes through the same verified path as write_plc_object_implementation (expectedBodyHash, removal guard, backup with BackupPath, read-back, file check). " +
        "A dry run returns Diff (the chart view before and after), Counts and Removals, and writes nothing. Run save_project afterwards and build_project to check. " +
        "Not gated by the safety toggles; recorded to the audit log.")]
    public static async Task<string> EditSfcChart(
        XaeShellSession session,
        SafetyGate safety,
        PlcProjectIndex index,
        [Description("Tree path of the POU or action with the SFC body.")] string treePath,
        [Description("The operations, applied in order (at most 50).")] SfcOperation[] operations,
        [Description("Body.BodyHash from the read. If the body changed since, nothing is written and the result is Conflict=true. Recommended.")] string? expectedBodyHash = null,
        [Description("Run every check and return Notes, Diff and Counts without writing. Default false.")] bool dryRun = false,
        [Description("The number of removals the edit may make (steps, transitions, jumps, branches, action associations, embedded bodies), as RemovalCount from a dry run. " +
            "It confirms every removal of the call and pins the count: a different count is refused. Without it, each removing operation needs confirmRemovals=true.")] int? allowRemoval = null,
        [Description("If the read-back differs from what was written, write the body from before back. Default false.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var ops = SfcEditor.Normalize(operations);
        var decision = safety.CheckAutomationOperation("EditSfcChart",
            $"{treePath}: {string.Join(", ", ops.Select(o => o.Operation).Distinct())}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var code = SfcCode(index, treePath);
        SfcEditResult? edit = null;
        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, body =>
        {
            edit = ApplySfc(treePath, body, ops, code, allowRemoval);
            return edit.Body;
        }, new PlcCodeWriteOptions(dryRun, AllowRemoval: allowRemoval)
        {
            ExpectedHash = expectedBodyHash,
            RestoreOnMismatch = restoreOnMismatch,
            // Removals were confirmed in the operations (confirmRemovals) or by allowRemoval; the editor refuses unconfirmed ones itself.
            ConfirmedRemovals = () => edit?.RemovalCount is > 0 ? edit.RemovalCount : null,
        }, decision.Reason, cancellationToken);
        AutomationTools.AuditOutcome(safety, "EditSfcChart", treePath, dryRun, result);

        var shaped = AutomationTools.PreviousToFile(result, treePath, "implementation", toFile: true);
        return Serialize(new
        {
            shaped.Applied, shaped.Succeeded, shaped.TreePath, Operations = ops.Select(o => o.Operation).ToList(), shaped.SafetyReason, shaped.Error,
            Notes = edit?.Notes, References = edit?.References is { Count: > 0 } r ? r : null,
            shaped.Conflict, shaped.CurrentHash, shaped.CurrentView, shaped.Blocked, shaped.BlockingDialog, shaped.MayHaveApplied,
            shaped.Verified, shaped.StoredState, shaped.StoredLength, shaped.OnDisk, shaped.File, shaped.Attempts, shaped.Warnings,
            shaped.Repairs, shaped.Removals, shaped.RemovalCount,
            shaped.Sha256Before, shaped.Sha256After, shaped.Changed, shaped.Diff, shaped.Counts, shaped.XmlChangedOutsideView, shaped.ChangedOutsideView,
            shaped.StoredDiff, shaped.RestoreState, shaped.BackupPath, shaped.OpenEditors, shaped.PreviousTextFile,
            shaped.PreviousText,
        });
    }

    internal static CfcEditResult ApplyCfc(string treePath, string body, IReadOnlyList<CfcElementOperation> ops, PlcSymbolContext symbols, string? declaration)
    {
        if (GraphicalBody.RootTagOf(body) != "CFC")
            throw new ArgumentException($"'{treePath}' has no CFC body (it is {XaeShellSession.GraphicalLanguage(body) ?? "ST"}); CFC operations work on CFC only.");
        return CfcEditor.Apply(body, ops, symbols, declaration);
    }

    internal static SfcEditResult ApplySfc(string treePath, string body, IReadOnlyList<SfcOperation> ops, SfcCodeContext? code, int? allowRemoval = null)
    {
        if (GraphicalBody.RootTagOf(body) != "SFC")
            throw new ArgumentException($"'{treePath}' has no SFC body (it is {XaeShellSession.GraphicalLanguage(body) ?? "ST"}); SFC operations work on SFC only.");
        return SfcEditor.Apply(body, ops, code, allowRemoval);
    }

    /// <summary>The declarations joined for the CFC instance check; null when none could be read.</summary>
    internal static string? JoinDeclarations(IEnumerable<string?> declarations)
    {
        var known = declarations.OfType<string>().ToList();
        return known.Count == 0 ? null : string.Join("\n", known);
    }

    /// <summary>
    /// The code of the POU that owns the chart (from the project index on disk), for the step references a rename or
    /// delete reports; null when the index does not have it or cannot tell which object it is.
    /// </summary>
    internal static SfcCodeContext? SfcCode(PlcProjectIndex? index, string treePath)
    {
        if (index is null)
            return null;
        try
        {
            return SfcCodeContext.FromTreePath(index, treePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string Serialize<T>(T value) => PlcToolJson.Serialize(value);
}
