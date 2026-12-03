using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TwinCatMcp.Source.Models;

namespace TwinCatMcp.Source;

/// <summary>
/// One semantic operation on an SFC body. Steps are named by their name, other elements by their Id (from
/// <see cref="SfcEditor.ListElements"/>).
/// </summary>
public sealed record SfcOperation(
    [property: Description("sfc_rename_step, sfc_delete_step, sfc_add_step_transition, sfc_set_transition, sfc_add_branch, sfc_add_jump, " +
        "sfc_set_action_association or sfc_set_initial_step.")]
    string Operation,
    [property: Description("The step's name: the step to change, or the step after which to insert (a transition operation takes the transition after this step).")]
    string? Step = null,
    [property: Description("An element's Id (from the element list), instead of step: a step, transition or branch.")]
    string? ElementId = null,
    [property: Description("sfc_rename_step: the new name. sfc_add_step_transition: the new step's name.")]
    string? NewName = null,
    [property: Description("sfc_add_step_transition, sfc_set_transition: the transition condition (an ST expression or a transition name).")]
    string? Condition = null,
    [property: Description("sfc_add_branch: alternative or parallel.")]
    string? Kind = null,
    [property: Description("sfc_add_branch: one entry per new branch: the condition of its transition (alternative) or the name of its step (parallel).")]
    string[]? Branches = null,
    [property: Description("sfc_add_jump: the step the jump goes to.")]
    string? Target = null,
    [property: Description("sfc_set_action_association: the action's name.")]
    string? Action = null,
    [property: Description("sfc_set_action_association: N, R, S, L, D, P, SD, DS, SL, P0 or P1 (default N).")]
    string? Qualifier = null,
    [property: Description("sfc_set_action_association: the time for L, D, SD, DS and SL (T#5S or a TIME variable).")]
    string? Time = null,
    [property: Description("sfc_set_action_association: true removes the association (needs confirmRemovals).")]
    bool? Remove = null,
    [property: Description("sfc_delete_step, sfc_set_action_association with remove: true to remove what the operation lists (or give allowRemoval for the whole edit).")]
    bool? ConfirmRemovals = null);

/// <summary>What the SFC editor did.</summary>
/// <param name="Body">The new body.</param>
/// <param name="Notes">One line per change, with the Ids of new elements.</param>
/// <param name="References">Places in the POU's code that name a renamed or deleted step (Step.x, Step.t or the bare name); they are not changed.</param>
/// <param name="Removals">What the edit removes, one line each.</param>
/// <param name="RemovalCount">The number to pass as allowRemoval to the write.</param>
public sealed record SfcEditResult(string Body, IReadOnlyList<string> Notes, IReadOnlyList<string> References, IReadOnlyList<string> Removals, int RemovalCount);

/// <summary>An element of an SFC chart with the Id the operations take.</summary>
/// <param name="Where">The sequence it is in: "root" or "branch 2 of 22L", with the position.</param>
public sealed record SfcElementInfo(string Id, string Kind, string Name, string Where);

/// <summary>
/// The code of the POU an SFC body belongs to (declaration, actions, transitions, methods), searched for references to a
/// step: the step flags <c>Step.x</c> and <c>Step.t</c> (and <c>_x</c>, <c>_t</c>), and the bare name.
/// </summary>
public sealed class SfcCodeContext(IReadOnlyList<(string Where, string Text)> texts)
{
    public IReadOnlyList<(string Where, string Text)> Texts { get; } = texts;

    /// <summary>The declaration and every member of a POU file, without the object's own SFC body.</summary>
    public static SfcCodeContext FromDocument(TcPlcObjectDocument document)
    {
        var texts = new List<(string, string)>();
        if (document.TryGetDeclarationText() is { Length: > 0 } declaration)
            texts.Add(("declaration", declaration));
        if (document.GetImplementationLanguage() is { } language && language != "SFC" &&
            (document.GetImplementationText() ?? document.GetGraphicalImplementationXml()) is { Length: > 0 } implementation)
            texts.Add(("implementation", implementation));
        foreach (var member in document.Members())
        {
            var path = member.Name.Split('.');
            if (document.TryGetDeclarationText(path) is { Length: > 0 } memberDeclaration)
                texts.Add(($"{member.Kind} {member.Name} declaration", memberDeclaration));
            if ((document.GetImplementationText(path) ?? document.GetGraphicalImplementationXml(path)) is { Length: > 0 } body)
                texts.Add(($"{member.Kind} {member.Name}", body));
        }
        return new SfcCodeContext(texts);
    }

    /// <summary>The code of the POU whose file holds the chart at <paramref name="treePath"/>; null when the index does not have it or cannot tell which object it is.</summary>
    public static SfcCodeContext? FromTreePath(PlcProjectIndex index, string treePath)
    {
        if (ChartOwner(index, treePath) is not { } owner)
            return null;
        var path = index.ResolvePath(owner);
        return File.Exists(path) ? FromDocument(TcPlcObjectDocument.Load(path)) : null;
    }

    /// <summary>
    /// The POU whose file holds the chart at <paramref name="treePath"/>: for "...^Prg^ActRun" the POU Prg when it has a
    /// member ActRun, otherwise the POU named by the last segment. Several POUs of that name (several PLC projects) are
    /// told apart by the folders of the tree path; null when that leaves more than one, or none.
    /// </summary>
    public static PlcObjectSummary? ChartOwner(PlcProjectIndex index, string treePath)
    {
        var segments = treePath.Split('^', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            return null;
        var last = segments[^1];
        if (segments.Length >= 2)
        {
            var owners = index.FindExact(segments[^2], PlcObjectKind.Pou)
                .Where(p => p.Members?.Any(m => string.Equals(m.Name, last, StringComparison.OrdinalIgnoreCase)) == true).ToList();
            if (owners.Count > 0)
                return Pick(owners, segments[..^2]);
        }
        return Pick(index.FindExact(last, PlcObjectKind.Pou), segments[..^1]);

        static PlcObjectSummary? Pick(IReadOnlyList<PlcObjectSummary> found, string[] folders)
        {
            if (found.Count <= 1)
                return found.FirstOrDefault();
            // The file's folders that the tree path names; the single best match wins.
            var scored = found.Select(f => (Object: f, Score: Path.GetDirectoryName(f.RelativePath)!
                    .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                    .Count(d => folders.Contains(d, StringComparer.OrdinalIgnoreCase))))
                .OrderByDescending(s => s.Score).ToList();
            return scored[0].Score > scored[1].Score ? scored[0].Object : null;
        }
    }

    /// <summary>Each place that names the step, as "where, line n: text".</summary>
    public IReadOnlyList<string> FindStepReferences(string step)
    {
        var name = Regex.Escape(step.Trim());
        var flag = new Regex($@"(?<![A-Za-z0-9_.]){name}\s*\.\s*_?[xXtT](?![A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var bare = new Regex($@"(?<![A-Za-z0-9_.]){name}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var found = new List<string>();
        foreach (var (where, text) in Texts)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var flags = flag.Matches(lines[i]).Select(m => m.Value).ToList();
                if (flags.Count > 0)
                    found.Add($"{where}, line {i + 1}: {string.Join(", ", flags)}");
                else if (bare.IsMatch(lines[i]))
                    found.Add($"{where}, line {i + 1}: mentions {step.Trim()}: {lines[i].Trim()}");
            }
        }
        return found;
    }
}

/// <summary>
/// Semantic edits of an SFC body (hardening plan, section 6). The caller names a step or an element Id and says
/// what to change; the server edits the parsed archive in the shape XAE stores (docs/GRAPHICAL_PROBES.md,
/// section 10): new elements get the attributes XAE writes, Ids above the largest one, IdParent of their owner,
/// list typing and the TypeList as XAE writes them. The result must pass <see cref="SfcValidator"/> without new
/// violations, or nothing is returned.
/// </summary>
public static class SfcEditor
{
    public static readonly IReadOnlyList<string> Operations =
    [
        "sfc_rename_step", "sfc_delete_step", "sfc_add_step_transition", "sfc_set_transition", "sfc_add_branch", "sfc_add_jump",
        "sfc_set_action_association", "sfc_set_initial_step",
    ];

    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
    private static readonly Regex ActionPath = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant);

    /// <summary>Checks the arguments of the operations before anything is read.</summary>
    public static IReadOnlyList<SfcOperation> Normalize(IReadOnlyList<SfcOperation>? operations)
    {
        if (operations is null || operations.Count == 0)
            throw new ArgumentException("operations is empty.");
        if (operations.Count > 50)
            throw new ArgumentException("At most 50 operations go in one edit.");
        var result = new List<SfcOperation>();
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            var name = op.Operation?.Trim().ToLowerInvariant() ?? "";
            if (!name.StartsWith("sfc_", StringComparison.Ordinal))
                name = "sfc_" + name;
            var where = $"operations[{i}] ({name})";
            if (!Operations.Contains(name))
                throw new ArgumentException($"operations[{i}]: operation must be one of {string.Join(", ", Operations)}.");
            var addressed = !string.IsNullOrWhiteSpace(op.Step) || !string.IsNullOrWhiteSpace(op.ElementId);
            if (!addressed)
                throw new ArgumentException($"{where}: give step (a step name) or elementId.");
            switch (name)
            {
                case "sfc_rename_step":
                    Need(op.NewName, "newName");
                    break;
                case "sfc_add_step_transition":
                    Need(op.NewName, "newName (the new step's name)");
                    Need(op.Condition, "condition");
                    break;
                case "sfc_set_transition":
                    Need(op.Condition, "condition");
                    break;
                case "sfc_add_branch":
                    Need(op.Kind, "kind (alternative or parallel)");
                    if (op.Kind!.Trim().ToLowerInvariant() is not ("alternative" or "parallel"))
                        throw new ArgumentException($"{where}: kind must be alternative or parallel.");
                    if (op.Branches is not { Length: > 0 })
                        throw new ArgumentException($"{where}: branches needs one entry per new branch (a condition for alternative, a step name for parallel).");
                    break;
                case "sfc_add_jump":
                    Need(op.Target, "target");
                    break;
                case "sfc_set_action_association":
                    Need(op.Action, "action");
                    if (op.Remove != true)
                        _ = SfcQualifier.Format(op.Qualifier ?? "N", op.Time);
                    break;
            }
            result.Add(op with { Operation = name });

            void Need(string? value, string what)
            {
                if (string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException($"{where}: {what} is needed.");
            }
        }
        return result;
    }

    /// <summary>Applies the operations in order and returns the new body.</summary>
    /// <param name="code">The POU's code, for the references a rename or delete reports; null skips that report.</param>
    /// <param name="allowRemoval">The removal count the caller expects (RemovalCount from a dry run), as for the other
    /// graphical edit tools. When given it confirms the removals of every operation, and the edit is refused unless the
    /// count is equal. When null, each removing operation needs confirmRemovals=true.</param>
    public static SfcEditResult Apply(string body, IReadOnlyList<SfcOperation> operations, SfcCodeContext? code = null, int? allowRemoval = null)
    {
        if (GraphicalBody.RootTagOf(body) != "SFC")
            throw new ArgumentException($"The body is not SFC (it is {GraphicalCodeRenderer.LanguageOf(body) ?? "ST"}); SFC operations work on SFC only.");
        var normalized = Normalize(operations);
        var document = SfcDocument.Parse(body);
        var state = new State(document, code, allowRemoval is not null);
        for (var i = 0; i < normalized.Count; i++)
        {
            state.Where = $"operations[{i}] ({normalized[i].Operation})";
            state.Run(normalized[i]);
            document.Refresh();
        }
        foreach (var repair in SfcValidator.RepairTypeList(document.Root))
            state.Notes.Add(repair);

        var result = document.Serialize();
        var check = SfcValidator.Check(body, result);
        if (check.Refused.Count > 0)
            throw new ArgumentException("The edit would break chart rules that the stored body does not break: " +
                                        string.Join(" | ", check.Refused.Take(10).Select(v => v.Text)) + ". Nothing was changed.");
        var removals = check.Removal.Count;
        if (allowRemoval is not null && allowRemoval != removals)
            throw new ArgumentException($"The edit removes {removals} item(s), but allowRemoval={allowRemoval}" +
                                        (removals > 0 ? $": {string.Join(" | ", check.Removal.Items)}. Pass allowRemoval={removals} if that is what you mean." : ". Leave allowRemoval out.") +
                                        " Nothing was changed.");
        if (removals > 0 && allowRemoval is null && !state.Confirmed)
            throw new ArgumentException($"The edit removes {removals} item(s) no operation confirmed: {string.Join(" | ", check.Removal.Items)}. " +
                                        $"Pass confirmRemovals=true on the operation, or allowRemoval={removals}.");
        return new SfcEditResult(check.Body, state.Notes, state.References, state.Removals, removals);
    }

    /// <summary>Every element of the chart with its Id, in stored order (the root sequence first, branches depth first).</summary>
    public static IReadOnlyList<SfcElementInfo> ListElements(string body)
    {
        var document = SfcDocument.Parse(body);
        var list = new List<SfcElementInfo>();
        foreach (var node in document.All())
        {
            if (node is SfcSegment)
                continue;
            var where = node switch
            {
                SfcActionAssociation => $"step {node.Parent?.Name}",
                _ when node.Segment is { Parent: null } => $"root, position {node.Index + 1}",
                _ when node.Segment is { } s => $"branch {s.Number} of {s.Parent?.Id}, position {node.Index + 1}",
                _ => "?",
            };
            var name = node switch
            {
                SfcStep s => s.IsInitial ? s.Name + " (initial)" : s.Name,
                SfcActionAssociation a => $"{a.QualifierText} {a.Action}",
                SfcBranch b => b.Parallel ? "parallel" : "alternative",
                _ => node.Name,
            };
            list.Add(new SfcElementInfo(node.Id ?? "", node.Kind.ToString(), name, where));
        }
        return list;
    }

    // ---- the operations -----------------------------------------------------------------------------------------

    private sealed class State(SfcDocument document, SfcCodeContext? code, bool countGiven)
    {
        public List<string> Notes { get; } = [];
        public List<string> References { get; } = [];
        public List<string> Removals { get; } = [];
        public bool Confirmed { get; private set; }
        public string Where { get; set; } = "";

        private ArgumentException Error(string message) => new($"{Where}: {message}");

        public void Run(SfcOperation op)
        {
            switch (op.Operation)
            {
                case "sfc_rename_step": RenameStep(op); break;
                case "sfc_delete_step": DeleteStep(op); break;
                case "sfc_add_step_transition": AddStepTransition(op); break;
                case "sfc_set_transition": SetTransition(op); break;
                case "sfc_add_branch": AddBranch(op); break;
                case "sfc_add_jump": AddJump(op); break;
                case "sfc_set_action_association": SetActionAssociation(op); break;
                case "sfc_set_initial_step": SetInitialStep(op); break;
                default: throw Error("unknown operation.");
            }
        }

        // ---- addressing ------------------------------------------------------------------------------------------

        private SfcNode Node(string id)
            => document.FindById(id) ?? throw Error($"there is no element with Id {id}. Read the element list for the Ids.");

        private SfcStep StepOf(SfcOperation op)
        {
            if (!string.IsNullOrWhiteSpace(op.ElementId))
                return Node(op.ElementId!) as SfcStep ?? throw Error($"element {op.ElementId} is not a step.");
            return document.FindStep(op.Step!) ?? throw Error($"the chart has no step {op.Step}. Steps: {string.Join(", ", document.Steps.Select(s => s.Name))}.");
        }

        /// <summary>The element to insert after: by Id, or the named step.</summary>
        private SfcNode Anchor(SfcOperation op)
        {
            var node = !string.IsNullOrWhiteSpace(op.ElementId) ? Node(op.ElementId!) : StepOf(op);
            if (node.Segment is null || node is SfcSegment or SfcActionAssociation)
                throw Error($"{node.Describe()} is not in a sequence.");
            return node;
        }

        /// <summary>A transition (or an alternative branch): by Id, or the element after the named step.</summary>
        private SfcNode TransitionOf(SfcOperation op, bool allowBranch)
        {
            SfcNode node;
            if (!string.IsNullOrWhiteSpace(op.ElementId))
            {
                node = Node(op.ElementId!);
            }
            else
            {
                var step = StepOf(op);
                var items = step.Segment!.Elements;
                node = step.Index + 1 < items.Count ? items[step.Index + 1] : throw Error($"nothing follows {step.Describe()}.");
            }
            if (node is SfcTransition || (allowBranch && node is SfcBranch { Parallel: false }))
                return node;
            throw Error($"{node.Describe()} is not a transition.");
        }

        private static SfcNode? Next(SfcNode node)
        {
            var items = node.Segment!.Elements;
            return node.Index + 1 < items.Count ? items[node.Index + 1] : null;
        }

        private long SegmentId(SfcNode node) => node.Segment?.IdNumber ?? throw Error($"{node.Segment?.Describe()} has no Id.");

        // ---- argument checks -------------------------------------------------------------------------------------

        private string StepName(string? name, ISet<string>? taken = null, SfcStep? except = null)
        {
            var trimmed = (name ?? "").Trim();
            if (!Identifier.IsMatch(trimmed))
                throw Error($"'{trimmed}' is not a valid step name (letters, digits and _, not starting with a digit).");
            if (document.Steps.Any(s => s != except && string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase)) ||
                taken?.Contains(trimmed) == true)
                throw Error($"the chart already has a step {trimmed}; step names are unique.");
            taken?.Add(trimmed);
            return trimmed;
        }

        private string Text(string? value, string what)
        {
            var trimmed = (value ?? "").Trim();
            if (trimmed.Length == 0)
                throw Error($"{what} is empty.");
            if (trimmed.Contains('"'))
                throw Error($"{what} contains a double quote; how XAE stores one inside an attribute value is not known, so the server does not write it.");
            return trimmed;
        }

        private void Report(string step, string what)
        {
            if (code is null)
            {
                Notes.Add($"The POU's code was not found in the project index (or its name is not unique there): references to {step} (Step.x, Step.t) were not checked.");
                return;
            }
            var found = code.FindStepReferences(step);
            if (found.Count == 0)
            {
                Notes.Add($"No references to {step} in the POU's code.");
                return;
            }
            Notes.Add($"{found.Count} place(s) in the POU's code name {step} and are not changed ({what}); see References.");
            References.AddRange(found);
        }

        // ---- operations ------------------------------------------------------------------------------------------

        private void RenameStep(SfcOperation op)
        {
            var step = StepOf(op);
            var old = step.Name;
            var name = StepName(op.NewName, except: step);
            var jumps = document.All().OfType<SfcJump>().Where(j => string.Equals(j.Target.Trim(), old, StringComparison.OrdinalIgnoreCase)).ToList();
            step.Attribute(SfcAttributeIds.Name)!.Set(name);
            foreach (var jump in jumps)
                jump.Attribute(SfcAttributeIds.Name)!.Set(name);
            Notes.Add($"Renamed step {old} ({step.Id}) to {name}" + (jumps.Count > 0 ? $"; {jumps.Count} jump(s) now go to {name} ({string.Join(", ", jumps.Select(j => j.Id))})." : "."));
            Report(old, "rename them yourself");
        }

        private void DeleteStep(SfcOperation op)
        {
            var step = StepOf(op);
            var segment = step.Segment ?? throw Error($"{step.Describe()} is not in a sequence.");
            if (step.IsInitial)
                throw Error($"{step.Describe()} is the initial step. Make another step initial first (sfc_set_initial_step).");
            var jumps = document.All().OfType<SfcJump>().Where(j => string.Equals(j.Target.Trim(), step.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (jumps.Count > 0)
                throw Error($"{jumps.Count} jump(s) go to {step.Name} ({string.Join(", ", jumps.Select(j => j.Id))}). Delete or change them first.");

            var items = segment.Elements;
            var index = step.Index;
            var partner = index + 1 < items.Count && items[index + 1] is SfcTransition next ? next
                : index > 0 && items[index - 1] is SfcTransition previous ? previous
                : throw Error($"{step.Describe()} has no transition next to it to delete with it; delete the branch around it in XAE.");
            if (segment.Parent is not null && items.Count == 2)
                throw Error($"deleting {step.Describe()} and {partner.Describe()} would leave {segment.Describe()} empty.");

            var removes = new List<string> { step.Describe() + $" ({step.Id})", partner.Describe() };
            removes.AddRange(step.Associations.Select(a => $"action association {a.QualifierText} {a.Action}"));
            var embedded = step.Embedded.Select(e => $"embedded {e.Field} of {step.Describe()}")
                .Concat(((SfcTransition)partner).Embedded.Select(e => $"embedded {e.Field} of {partner.Describe()}")).ToList();
            removes.AddRange(embedded);
            var referenced = step.Associations.Select(a => a.Action)
                .Concat(new[] { SfcAttributeIds.EntryAction, SfcAttributeIds.MainAction, SfcAttributeIds.ExitAction }.Select(g => step.AttributeValue(g) ?? ""))
                .Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var listed = string.Join("; ", removes) + (referenced.Count > 0 ? $". The step calls the actions {string.Join(", ", referenced)}, which stay in the POU" : "");
            if (op.ConfirmRemovals != true && !countGiven)
                throw Error($"deleting {step.Name} removes: {listed}. Pass confirmRemovals=true (or allowRemoval with the count) to delete it.");

            SfcDocument.Detach(step.Element);
            SfcDocument.Detach(partner.Element);
            Confirmed = true;
            Removals.AddRange(removes);
            Notes.Add($"Deleted {listed}.");
            Report(step.Name, "the step no longer exists");
        }

        private void AddStepTransition(SfcOperation op)
        {
            var anchor = Anchor(op);
            var name = StepName(op.NewName);
            var condition = Text(op.Condition, "condition");
            var parent = SegmentId(anchor);
            var kind = anchor is SfcJump ? 'J' : SfcDocument.LastKind(anchor);
            List<XElement> items;
            switch (kind)
            {
                case 'S':
                    items = [document.NewTransition(condition, parent), document.NewStep(name, parent)];
                    break;
                case 'T':
                    items = [document.NewStep(name, parent), document.NewTransition(condition, parent)];
                    break;
                default:
                    throw Error($"a step and a transition go after a step or a transition, not after {anchor.Describe()}.");
            }
            SfcDocument.Insert(anchor.Segment!, anchor.Index + 1, items);
            var ids = items.Select(i => GraphicalRules.FieldValue(i, "Id")).ToList();
            Notes.Add(kind == 'S'
                ? $"Added transition {condition} ({ids[0]}) and step {name} ({ids[1]}) after {anchor.Describe()}."
                : $"Added step {name} ({ids[0]}) and transition {condition} ({ids[1]}) after {anchor.Describe()}.");
        }

        private void SetTransition(SfcOperation op)
        {
            var transition = (SfcTransition)TransitionOf(op, allowBranch: false);
            // VariableName only names the transition's variable (XAE stores "Init__to__Init" in a new chart); the
            // condition is still the Name. Live acceptance: changed Name, kept VariableName, built, exported the new condition.
            var bodies = transition.Embedded.Where(e => e.Field != "VariableName").ToList();
            if (bodies.Count > 0)
                throw Error($"{transition.Describe()} keeps its condition in {string.Join(", ", bodies.Select(e => e.Field))}; change it in XAE.");
            var condition = Text(op.Condition, "condition");
            var old = transition.Condition;
            transition.Attribute(SfcAttributeIds.Name)!.Set(condition);
            Notes.Add($"Transition {transition.Id}: condition {old} -> {condition}.");
        }

        private void AddBranch(SfcOperation op)
        {
            var parallel = op.Kind!.Trim().Equals("parallel", StringComparison.OrdinalIgnoreCase);
            var anchor = parallel ? TransitionOf(op, allowBranch: true) : Anchor(op);
            if (!parallel && SfcDocument.LastKind(anchor) != 'S')
                throw Error($"an alternative branch goes after a step, not after {anchor.Describe()}.");
            var segment = anchor.Segment!;
            var parent = SegmentId(anchor);
            var next = Next(anchor);
            var moved = (parallel ? next is SfcStep : next is SfcTransition) ? next : null;
            if (next is not null && moved is null)
                throw Error(parallel
                    ? $"{anchor.Describe()} is followed by {next.Describe()}; a parallel branch goes between a transition and a step, which becomes its first branch."
                    : $"{anchor.Describe()} is followed by {next.Describe()}; an alternative branch goes between a step and a transition, which becomes its first branch.");

            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = op.Branches!.Select(b => parallel ? StepName(b, taken) : Text(b, "a branch condition")).ToList();
            if (entries.Count + (moved is null ? 0 : 1) < 2)
                throw Error("a branch needs at least two branches; give more entries in branches.");

            var contents = new List<Func<long, IEnumerable<XElement>>>();
            if (moved is not null)
                contents.Add(_ => [SfcDocument.Detach(moved.Element)]);
            foreach (var entry in entries)
                contents.Add(id => [parallel ? document.NewStep(entry, id) : document.NewTransition(entry, id)]);
            var index = anchor.Index + 1;
            var branch = document.NewBranch(parallel, parent, contents);
            SfcDocument.Insert(segment, index, [branch]);
            Notes.Add($"Added a{(parallel ? " parallel" : "n alternative")} branch ({GraphicalRules.FieldValue(branch, "Id")}) after {anchor.Describe()} with {contents.Count} branches" +
                      (moved is null ? "" : $"; {moved.Describe()} is its first branch") + $"; new {(parallel ? "steps" : "transitions")}: {string.Join(", ", entries)}.");
        }

        private void AddJump(SfcOperation op)
        {
            var transition = TransitionOf(op, allowBranch: true);
            if (Next(transition) is { } next)
                throw Error($"{transition.Describe()} is followed by {next.Describe()}; a jump goes at the end of a sequence.");
            var target = document.FindStep(op.Target!) ?? throw Error($"the chart has no step {op.Target}.");
            var jump = document.NewJump(target.Name, SegmentId(transition));
            SfcDocument.Insert(transition.Segment!, transition.Index + 1, [jump]);
            Notes.Add($"Added a jump to {target.Name} ({GraphicalRules.FieldValue(jump, "Id")}) after {transition.Describe()}.");
        }

        private void SetActionAssociation(SfcOperation op)
        {
            var step = StepOf(op);
            var action = op.Action!.Trim();
            if (!ActionPath.IsMatch(action))
                throw Error($"'{action}' is not an action name.");
            var existing = step.Associations.FirstOrDefault(a => string.Equals(a.Action.Trim(), action, StringComparison.OrdinalIgnoreCase));
            if (op.Remove == true)
            {
                if (existing is null)
                    throw Error($"{step.Describe()} has no association with {action}.");
                var what = $"action association {existing.QualifierText} {existing.Action} of {step.Describe()}";
                if (op.ConfirmRemovals != true && !countGiven)
                    throw Error($"removing it removes the {what}. Pass confirmRemovals=true (or allowRemoval with the count).");
                SfcDocument.Detach(existing.Element);
                Confirmed = true;
                Removals.Add(what);
                Notes.Add($"Removed the {what}.");
                return;
            }

            string qualifier;
            try
            {
                qualifier = SfcQualifier.Format(op.Qualifier ?? "N", op.Time);
            }
            catch (ArgumentException ex)
            {
                throw Error(ex.Message);
            }
            if (existing is not null)
            {
                var old = existing.QualifierText;
                existing.Attribute(SfcAttributeIds.Qualifier)!.Set(qualifier);
                Notes.Add($"Action {existing.Action} of {step.Describe()}: qualifier {old} -> {qualifier}.");
            }
            else
            {
                var list = SfcDocument.InnerList(step.Element) ?? throw Error($"{step.Describe()} has no element list for actions.");
                var association = document.NewAssociation(action, qualifier, step.IdNumber ?? -1);
                association.SetAttributeValue("t", "SFCActionAssociation");
                list.Add(association);
                SfcDocument.Tidy(list);
                Notes.Add($"Added action {action} with qualifier {qualifier} to {step.Describe()} ({GraphicalRules.FieldValue(association, "Id")}).");
            }
            if (SfcQualifier.Split(qualifier).Time is not null)
                Notes.Add($"The time is stored after the qualifier (\"{qualifier}\"). This form is taken from the PLCopen export, not yet from a body XAE wrote; build to check.");
        }

        private void SetInitialStep(SfcOperation op)
        {
            var step = StepOf(op);
            var others = document.Steps.Where(s => s != step && s.IsInitial).ToList();
            foreach (var other in others)
                other.Attribute(SfcAttributeIds.InitStep)!.Set("FALSE");
            (step.Attribute(SfcAttributeIds.InitStep) ?? throw Error($"{step.Describe()} has no InitStep attribute.")).Set("TRUE");
            Notes.Add($"{step.Name} is the initial step" + (others.Count > 0 ? $" (was {string.Join(", ", others.Select(o => o.Name))})." : "."));
        }
    }
}
