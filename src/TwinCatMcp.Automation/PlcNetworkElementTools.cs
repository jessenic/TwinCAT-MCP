using System.ComponentModel;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using TwinCatMcp.Source.Models;

namespace TwinCatMcp.Automation;

/// <summary>
/// edit_plc_network_elements: semantic edits of an FBD/LD body (rename an operand, set a pin modifier or coil kind,
/// change network texts, move, copy or delete a network, add an input, a coil or a function block call). The server
/// edits the parsed body (<see cref="NwlEditor"/>) and writes it through the same verified pipeline as every other
/// graphical write: hash precondition, format rules, removal guard, backup, read-back.
/// </summary>
[McpServerToolType]
public static class PlcNetworkElementTools
{
    internal const string OperationsNote =
        "Operations (each names its element by elementId from read_plc_object_code listElements=true, and its network by networkId from Body.Networks): " +
        "rename_operand (elementId + newName for one operand, or oldName + newName for every operand in the body, or in one network with networkId; paths old.x and old[i] follow; jump labels are not touched); " +
        "set_operand_text (elementId + text: a variable, path or literal); " +
        "set_pin_modifier (elementId of the box + pin (1-based) or pinName + modifier none|negated|rising|falling: stored on the item that feeds the pin, the operand's Flags or the feeding box's Flags, " +
        "as XAE writes it; the box's InputFlags entry is cleared, so the pin never has two encodings); " +
        "set_coil_kind (elementId of the coil + kind assign|negated|set|reset); " +
        "set_network_title, set_network_comment (networkId + text); set_network_label (networkId + text; a label that a jump uses is renamed only with updateJumps=true, which renames the jumps too; cleared only when no jump uses it); " +
        "set_network_commented_out (networkId + commentedOut); move_network (networkId + position); " +
        "duplicate_network (networkId + optional position: new Ids, new rung-condition VarIds, BranchCounter raised, the copy's label gets a suffix); " +
        "delete_network (networkId; refused while a jump goes to its label); " +
        "add_operator_input (elementId of an AND/OR/XOR/ADD/MUL/MAX/MIN/MUX box + text + optional pin); append_coil (networkId or elementId of the assignment + text + optional kind); " +
        "add_fb_call (boxType + instance + inputs {pin: operand} + outputs {pin: variable} + optional position and title: a new network with the call; the instance must be declared " +
        "with that type; pins come from the block's declaration in the project or the built-in table of TON, TOF, TP, R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD; " +
        "a library block needs inputPins and outputPins and is reported in Unchecked); " +
        "change_fb_type (elementId of a function block box + boxType: the box is rebuilt with the new Instance.Type and pin lists; connections keep their pin by name). " +
        "A changed BoxType is accepted only from change_fb_type; a whole-body or network write that changes the type of an existing box is refused. " +
        "Operand.Type is a cache XAE never refills: when it is filled, the new type comes from the declarations (the object, its POU, global lists, DUTs and function blocks " +
        "of the project), or from type; otherwise the change is refused. ";

    [McpServerTool, Description("Changes elements of an FBD/LD body by meaning instead of by XML: rename an operand, set an operand's text, negate a pin or give it an edge, make a coil set, " +
        "reset or negated, change a network's title, comment, label or commented-out state, move, copy or delete a network, add an operator input, a coil or a function block call. " +
        "Operations run in order on the current body. " + OperationsNote +
        "The write goes through the same verified path as write_plc_object_implementation (expectedBodyHash and expectedNetworkHash preconditions, format rules on the stored and new body, " +
        "removal guard, backup with BackupPath, read-back, file check, protection of the POU's other members). Notes lists each change with the Ids of new elements. " +
        "A dry run returns Diff (the view per changed network), Counts, Repairs and Removals, and writes nothing. Run SaveProject afterwards and BuildProject to check. " +
        "For an instance that is not declared yet, use edit_plc_object with the new declaration and elementOperations in one transaction. " +
        "Not gated by the safety toggles; recorded to the audit log.")]
    public static async Task<string> EditPlcNetworkElements(
        XaeShellSession session,
        SafetyGate safety,
        PlcProjectIndex index,
        [Description("Tree path of the POU, action, method or accessor with the FBD/LD body.")] string treePath,
        [Description("The operations, applied in order (at most 50).")] NwlElementOperation[] operations,
        [Description("Body.BodyHash from the read. If the body changed since, nothing is written and the result is Conflict=true. Recommended.")] string? expectedBodyHash = null,
        [Description("Run every check and return Notes, Diff and Counts without writing. Default false.")] bool dryRun = false,
        [Description("The number of removals the edit may make (operands, boxes, inputs, flags, cleared titles), as RemovalCount from a dry run. Omit when nothing is to be removed.")] int? allowRemoval = null,
        [Description("If the read-back differs from what was written, write the body from before back. Default false.")] bool restoreOnMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var ops = NwlEditor.Normalize(operations);
        var decision = safety.CheckAutomationOperation("EditPlcNetworkElements",
            $"{treePath}: {string.Join(", ", ops.Select(o => o.Operation).Distinct())}");
        if (!dryRun && !decision.IsAllowed)
            return Serialize(new PlcCodeWriteResult(Applied: false, Succeeded: false, treePath, PreviousText: null, decision.Reason, Error: null));

        var symbols = await PlcSymbolContexts.ForObjectAsync(session, index, treePath, null, cancellationToken);
        var build = await session.TwinCatBuildNumberAsync(cancellationToken);
        NwlEditResult? edit = null;
        var result = await session.WritePlcObjectCodeAsync(treePath, implementation: true, body =>
        {
            if (!NwlNetworks.IsNwl(body))
                throw new ArgumentException($"'{treePath}' has no FBD/LD body (it is {XaeShellSession.GraphicalLanguage(body) ?? "ST"}); element operations work on FBD/LD only.");
            edit = NwlEditor.Apply(body, ops, symbols, build);
            return edit.Body;
        }, new PlcCodeWriteOptions(dryRun, AllowRemoval: allowRemoval, Scope: () => edit?.Scope)
        {
            ExpectedHash = expectedBodyHash,
            RestoreOnMismatch = restoreOnMismatch,
            Precondition = body => CheckNetworks(body, ops),
        }, decision.Reason, cancellationToken);
        AutomationTools.AuditOutcome(safety, "EditPlcNetworkElements", treePath, dryRun, result);

        var shaped = AutomationTools.PreviousToFile(result, treePath, "implementation", toFile: true);
        return Serialize(new
        {
            shaped.Applied, shaped.Succeeded, shaped.TreePath, Operations = ops.Select(o => o.Operation).ToList(), shaped.SafetyReason, shaped.Error,
            Notes = edit?.Notes, Unchecked = edit?.Unchecked is { Count: > 0 } u ? u : null,
            shaped.Conflict, shaped.CurrentHash, shaped.CurrentView, shaped.Blocked, shaped.BlockingDialog, shaped.MayHaveApplied,
            shaped.Verified, shaped.StoredState, shaped.StoredLength, shaped.OnDisk, shaped.File, shaped.Attempts, shaped.Warnings,
            shaped.Repairs, shaped.Removals, shaped.RemovalCount,
            shaped.Sha256Before, shaped.Sha256After, shaped.Changed, shaped.Diff, shaped.Counts, shaped.XmlChangedOutsideView, shaped.ChangedOutsideView,
            shaped.StoredDiff, shaped.RestoreState, shaped.BackupPath, shaped.OpenEditors, shaped.PreviousTextFile,
            shaped.PreviousText,
        });
    }

    /// <summary>Every network an operation names by Id exists in the body as read and has the expected hash.</summary>
    internal static PlcWriteConflict? CheckNetworks(string body, IReadOnlyList<NwlElementOperation> operations)
    {
        if (!NwlNetworks.IsNwl(body))
            return null; // the edit refuses with its own message
        foreach (var op in operations.Where(o => !string.IsNullOrWhiteSpace(o.NetworkId)))
        {
            var (_, conflict) = PlcWriteProtocol.CheckNetwork(body, op.NetworkId!, op.ExpectedNetworkHash);
            if (conflict is not null)
                return conflict;
        }
        return null;
    }

    private static string Serialize<T>(T value) => PlcToolJson.Serialize(value);
}

/// <summary>Builds the <see cref="PlcSymbolContext"/> of an object from XAE (its declarations) and the project index (other declarations).</summary>
internal static class PlcSymbolContexts
{
    /// <param name="declarationOverride">The declaration the object will have (edit_plc_object writes it first), instead of the current one.</param>
    public static async Task<PlcSymbolContext> ForObjectAsync(XaeShellSession session, PlcProjectIndex? index, string treePath, string? declarationOverride,
        CancellationToken ct)
        => ForDeclarations(await DeclarationsAsync(session, treePath, declarationOverride, ct), index);

    /// <summary>The object's declaration and, for an action, method or accessor, the declaration of the POU that owns it.</summary>
    public static async Task<IReadOnlyList<string?>> DeclarationsAsync(XaeShellSession session, string treePath, string? declarationOverride, CancellationToken ct)
    {
        var declarations = new List<string?>();
        try
        {
            declarations.Add(declarationOverride ?? await session.ReadPlcDeclarationAsync(treePath, ct));
            // An action, method or accessor sees the variables of the POU that owns it.
            var segments = treePath.Split('^');
            for (var depth = 1; depth <= 2 && segments.Length - depth > 1; depth++)
            {
                var owner = await session.ReadPlcDeclarationAsync(string.Join('^', segments[..^depth]), ct);
                if (owner is not null && PlcDeclarationParser.Parse(owner).Kind is "FUNCTION_BLOCK" or "PROGRAM" or "FUNCTION")
                {
                    declarations.Add(owner);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            // Without XAE nothing local is known; the operations then refuse what needs a type.
        }
        return declarations;
    }

    public static PlcSymbolContext ForDeclarations(IEnumerable<string?> declarations, PlcProjectIndex? index)
    {
        if (index is null)
            return new PlcSymbolContext(declarations);
        return new PlcSymbolContext(declarations,
            name =>
            {
                var found = index.FindExact(name).Where(o => o.Kind is PlcObjectKind.Pou or PlcObjectKind.Dut).ToList();
                return found.Count == 1 ? TcPlcObjectDocument.Load(index.ResolvePath(found[0])).TryGetDeclarationText() : null;
            },
            () => index.All().Where(o => o.Kind == PlcObjectKind.Gvl)
                .Select(o => (o.Name, TcPlcObjectDocument.Load(index.ResolvePath(o)).TryGetDeclarationText() ?? ""))
                .ToList());
    }
}
