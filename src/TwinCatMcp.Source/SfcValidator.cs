using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>One broken chart rule, with the element it belongs to (for the outline in the view).</summary>
internal sealed record SfcFinding(XElement Owner, string Rule, GraphicalRuleAction Action, string Detail, string Message);

/// <summary>
/// Checks SFC bodies before they are written (hardening plan, section 4.4), with the shape XAE stores
/// (docs/GRAPHICAL_PROBES.md, section 10):
/// <list type="bullet">
/// <item>Chart rules: exactly one initial step; step names are identifiers and unique; steps and transitions
/// alternate (an alternative branch counts as a transition at both ends, a parallel branch as a step); a jump
/// follows a transition and ends its sequence; jump targets exist; an alternative branch starts with a transition
/// and ends with a transition or a jump, a parallel branch starts and ends with a step, every branch has at least
/// two non-empty branches; no transition has an empty condition; action associations have an action and an IEC
/// qualifier.</item>
/// <item>Archive rules: the fields of each element kind as XAE writes them, attribute values as strings in double
/// quotes, one Id space, IdParent pointing at the owner, list typing and the TypeList.</item>
/// </list>
/// Like <see cref="NwlValidator"/> the check is differential: only what an edit introduces is refused. Removals of
/// steps, transitions, jumps, branches and action associations are counted by the removal guard.
///
/// A structural change must also be one XAE was shown to store, build and export as written (the reaction table and
/// the per-operation tests, docs/GRAPHICAL_PROBES.md section 12): new steps, transitions, jumps, branches and action
/// associations; removed steps, transitions and action associations; the one element after the anchor moved into a
/// new branch (sfc_add_branch). Anything else (an element that changes its kind, elements that change their order,
/// one moved into another sequence, a removed branch or jump, an embedded action or transition body that changes or
/// goes, an element type the server does not know) is refused with the reason (<see cref="UnprovenChanges"/>).
/// Removals are counted by Id, so a step deleted in one place and added in another counts as a removal.
/// </summary>
public static class SfcValidator
{
    private static readonly Regex IdentifierForm = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
    private static readonly Regex PathForm = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant);
    private static readonly Regex GuidForm = new(@"^\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?$", RegexOptions.CultureInvariant);
    private static readonly Regex IntForm = new(@"^-?\d+$", RegexOptions.CultureInvariant);

    /// <summary>The fields of each element kind, as XAE writes them (both builds).</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> KnownFields = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["SFCStep"] =
        [
            "EmbeddedMainAction", "EmbeddedEntryAction", "EmbeddedExitAction", "EmbeddedMainActionProperties", "EmbeddedEntryActionProperties",
            "EmbeddedExitActionProperties", "ElementList", "Attributes", "Id", "IdParent",
        ],
        ["SFCTransition"] = ["VariableName", "EmbeddedTransition", "EmbeddedTransitionProperties", "Attributes", "Id", "IdParent"],
        ["SFCJump"] = ["Attributes", "Id", "IdParent"],
        ["SFCActionAssociation"] = ["Attributes", "Id", "IdParent"],
        ["SFCBranch"] = ["ElementList", "Attributes", "Id", "IdParent"],
        ["SFCSegment"] = ["ElementList", "Attributes", "Id", "IdParent"],
    };

    /// <summary>Every rule a body breaks that has no stored version (a new object, an import).</summary>
    public static IReadOnlyList<GraphicalViolation> Validate(string body) => Collect(GraphicalXml.Parse(body));

    /// <summary>Checks an edit: TypeList repair, differential validation, removal guard.</summary>
    /// <param name="allowRemoval">The removal count the caller expects (from a dry run); null when nothing may be removed.</param>
    public static GraphicalCheckResult Check(string? previousBody, string newBody, int? allowRemoval = null)
    {
        var newRoot = GraphicalXml.Parse(newBody);
        XElement? oldRoot = null;
        if (previousBody is not null)
        {
            try
            {
                var parsed = GraphicalXml.Parse(previousBody);
                if (parsed.Name.LocalName == "SFC")
                    oldRoot = parsed;
            }
            catch (XmlException) { }
        }

        var repairs = new List<string>();
        if (Data(newRoot) is { } newData && newRoot.Element("XmlArchive")?.Element("TypeList") is not null)
        {
            var oldKeys = new HashSet<string>(StringComparer.Ordinal);
            if (oldRoot is not null && Data(oldRoot) is { } oldData)
                CheckTypeList(oldRoot, oldData, (key, _, _) => oldKeys.Add(key));
            var newKeys = new List<string>();
            CheckTypeList(newRoot, newData, (key, _, _) => newKeys.Add(key));
            repairs.AddRange(GraphicalRules.RepairTypeList(newRoot, newKeys.Where(k => !oldKeys.Contains(k))));
        }

        var body = repairs.Count > 0 ? GraphicalXml.Serialize(newRoot) : newBody;
        var before = oldRoot is null ? [] : Collect(oldRoot);
        var after = Collect(newRoot);
        var result = Result(body, before, after, repairs, Removal(oldRoot, newRoot, allowRemoval));
        if (oldRoot is null)
            return result;
        var unproven = UnprovenChanges(oldRoot, newRoot);
        return unproven.Count == 0 ? result : result with { Refused = [.. result.Refused, .. unproven] };
    }

    /// <summary>Node kinds an edit may add: XAE stored, built and exported each as written.</summary>
    private static readonly HashSet<SfcKind> ProvenAdditions = [SfcKind.Step, SfcKind.Transition, SfcKind.Jump, SfcKind.Branch, SfcKind.Segment, SfcKind.ActionAssociation];

    /// <summary>Node kinds an edit may remove: a step with its transition, and an action association.</summary>
    private static readonly HashSet<SfcKind> ProvenRemovals = [SfcKind.Step, SfcKind.Transition, SfcKind.ActionAssociation];

    /// <summary>
    /// The structural changes from <paramref name="oldRoot"/> to <paramref name="newRoot"/> that no probe has shown
    /// XAE to accept unchanged. Elements are matched by Id; elements without an Id are not compared.
    /// </summary>
    public static List<GraphicalViolation> UnprovenChanges(XElement oldRoot, XElement newRoot)
    {
        var found = new List<GraphicalViolation>();
        SfcDocument before, after;
        try
        {
            before = SfcDocument.Parse(GraphicalXml.Serialize(oldRoot));
            after = SfcDocument.Parse(GraphicalXml.Serialize(newRoot));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or XmlException)
        {
            return found; // the chart rules report a body that cannot be read
        }
        static Dictionary<string, SfcNode> ById(SfcDocument d)
        {
            var map = new Dictionary<string, SfcNode>(StringComparer.Ordinal);
            foreach (var node in d.All())
                if (node.Id is { } id)
                    map.TryAdd(id, node);
            return map;
        }
        var old = ById(before);
        var now = ById(after);
        void Refuse(SfcNode node, string detail, string message) =>
            found.Add(new GraphicalViolation("unproven-change", GraphicalRuleAction.Enforce, node.Describe(), message) { Detail = detail, Path = node.Id ?? "" });
        const string Advice = " The server writes only structural changes XAE was shown to store and build as written; make this change in XAE.";

        foreach (var (id, node) in old)
        {
            if (node.Parent is null)
                continue; // the root segment
            if (!now.TryGetValue(id, out var current))
            {
                if (!ProvenRemovals.Contains(node.Kind))
                    Refuse(node, "removed", $"{node.Describe()} ({id}) is removed. Removing a {node.Kind.ToString().ToLowerInvariant()} is not proven in XAE." + Advice);
                continue;
            }
            if (current.Kind != node.Kind || current.Type != node.Type)
            {
                Refuse(current, "kind", $"element {id} was a {node.Type} and is now a {current.Type}." + Advice);
                continue;
            }
            var oldParent = node.Parent.Id;
            var newParent = current.Parent?.Id;
            if (oldParent != newParent && !MovedIntoNewBranch(node, current, old, now))
                Refuse(current, "moved", $"{current.Describe()} ({id}) moved from {node.Parent.Describe()} to {current.Parent?.Describe() ?? "nowhere"}. " +
                                          "Moving an element is proven only as sfc_add_branch does it: the one element after the anchor becomes the first branch of the new branch." + Advice);
            var bodiesBefore = EmbeddedBodies(node);
            var bodiesAfter = EmbeddedBodies(current);
            if (!SameEmbedded(bodiesBefore, bodiesAfter))
            {
                var changed = bodiesBefore.Keys.Union(bodiesAfter.Keys)
                    .Where(k => !bodiesBefore.TryGetValue(k, out var b) || !bodiesAfter.TryGetValue(k, out var a) || b != a).ToList();
                Refuse(current, "embedded", $"{current.Describe()} ({id}): the embedded {string.Join(", ", changed)} " +
                                             $"{(changed.All(k => !bodiesAfter.ContainsKey(k)) ? "is removed" : "changes")}. Writing an embedded action or transition body is not proven in XAE." + Advice);
            }
        }

        // Order: the elements that stay under the same owner keep their order (a sequence, a step's actions, a branch's branches).
        foreach (var parent in after.All())
        {
            if (parent.Id is not { } parentId || !old.TryGetValue(parentId, out var oldOwner))
                continue;
            var kept = Children(parent).Where(c => c.Id is { } cid && old.TryGetValue(cid, out var o) && o.Parent?.Id == parentId).Select(c => c.Id!).ToList();
            var keptSet = kept.ToHashSet(StringComparer.Ordinal);
            var previous = Children(oldOwner).Where(c => c.Id is { } cid && keptSet.Contains(cid)).Select(c => c.Id!).ToList();
            if (!kept.SequenceEqual(previous, StringComparer.Ordinal))
                Refuse(parent, "order", $"the elements of {parent.Describe()} ({parentId}) change their order " +
                                        $"({string.Join(", ", previous.Select(i => old[i].Describe()))} -> {string.Join(", ", kept.Select(i => now[i].Describe()))}). " +
                                        "Reordering elements is not proven in XAE, and it changes the sequence." + Advice);
        }
        foreach (var (id, node) in now)
        {
            if (old.ContainsKey(id) || node.Parent is null)
                continue;
            if (!ProvenAdditions.Contains(node.Kind))
                Refuse(node, "added", $"{node.Describe()} ({id}) is new, and a new {node.Type} is not proven in XAE." + Advice);
        }
        return found;
    }

    /// <summary>
    /// The move sfc_add_branch makes: the element is the only element of the first branch of a new branch, and that
    /// branch stands where the element stood: in the same sequence, between the same elements (elements added or
    /// removed around it by the same edit are skipped).
    /// </summary>
    private static bool MovedIntoNewBranch(SfcNode before, SfcNode after, Dictionary<string, SfcNode> old, Dictionary<string, SfcNode> now)
    {
        if (after.Parent is not SfcSegment { Id: { } segmentId } segment || old.ContainsKey(segmentId) ||
            segment.Parent is not SfcBranch { Id: { } branchId } branch || old.ContainsKey(branchId))
            return false;
        if (branch.Segments.Count == 0 || branch.Segments[0] != segment || segment.Elements.Count != 1)
            return false;
        if (branch.Segment?.Id is not { } holder || holder != before.Parent?.Id)
            return false;
        // The neighbours that exist in both bodies, on each side.
        static string? Neighbour(IReadOnlyList<SfcNode> items, int index, int step, Dictionary<string, SfcNode> other)
        {
            for (var i = index + step; i >= 0 && i < items.Count; i += step)
            {
                if (items[i].Id is { } id && other.ContainsKey(id))
                    return id;
            }
            return null;
        }
        var oldItems = before.Segment!.Elements;
        var newItems = branch.Segment!.Elements;
        return Neighbour(oldItems, before.Index, -1, now) == Neighbour(newItems, branch.Index, -1, old) &&
               Neighbour(oldItems, before.Index, 1, now) == Neighbour(newItems, branch.Index, 1, old);
    }

    private static IReadOnlyList<SfcNode> Children(SfcNode node) => node switch
    {
        SfcSegment s => s.Elements,
        SfcStep step => step.Actions,
        _ => node.Segments,
    };

    /// <summary>The embedded bodies of a step or transition (field name to stored XML); empty for other elements.</summary>
    private static Dictionary<string, string> EmbeddedBodies(SfcNode node)
    {
        var embedded = node switch
        {
            SfcStep s => s.Embedded,
            SfcTransition t => t.Embedded,
            _ => [],
        };
        return embedded.ToDictionary(e => e.Field, e => e.Element.ToString(SaveOptions.DisableFormatting), StringComparer.Ordinal);
    }

    private static bool SameEmbedded(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>Repairs every TypeList fault of a body (missing, unused or wrong-GUID types); one line per change.</summary>
    internal static List<string> RepairTypeList(XElement root)
    {
        if (Data(root) is not { } data || root.Element("XmlArchive")?.Element("TypeList") is null)
            return [];
        var keys = new List<string>();
        CheckTypeList(root, data, (key, _, _) => keys.Add(key));
        return GraphicalRules.RepairTypeList(root, keys);
    }

    private static XElement? Data(XElement? root) => root?.Element("XmlArchive")?.Element("Data")?.Element("o");

    // ---- chart rules --------------------------------------------------------------------------------------------

    /// <summary>The chart rules (section 4.4) on a parsed chart; <paramref name="fallback"/> owns a finding about a missing root.</summary>
    internal static List<SfcFinding> ChartFindings(SfcSegment? main, XElement fallback)
    {
        var found = new List<SfcFinding>();
        void Add(SfcNode node, string rule, string detail, string message, GraphicalRuleAction action = GraphicalRuleAction.Enforce)
            => found.Add(new SfcFinding(node.Element, rule, action, detail, message));

        if (main is null)
        {
            found.Add(new SfcFinding(fallback, "structure", GraphicalRuleAction.Enforce, "root", "the body has no root segment (a Root field of type SFCSegment)."));
            return found;
        }

        var all = SfcDocument.Walk(main).ToList();
        var steps = all.OfType<SfcStep>().ToList();

        var initial = steps.Where(s => s.IsInitial).ToList();
        if (initial.Count != 1)
            Add(main, "initial-step", initial.Count.ToString(CultureInfo.InvariantCulture), initial.Count == 0
                ? "the chart has no initial step; exactly one step needs InitStep TRUE."
                : $"the chart has {initial.Count} initial steps ({string.Join(", ", initial.Select(s => s.Name))}); exactly one is allowed.");

        var seen = new Dictionary<string, SfcStep>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            if (!IdentifierForm.IsMatch(step.Name))
                Add(step, "step-name", "form", $"the step name '{step.Name}' is not an identifier (letters, digits and _, not starting with a digit).");
            else if (seen.TryGetValue(step.Name, out var first))
                Add(step, "step-name", "duplicate|" + step.Name.ToLowerInvariant(), $"the step name {step.Name} is also used by another step ({first.Name}); step names are unique.");
            else
                seen[step.Name] = step;
        }

        foreach (var segment in all.OfType<SfcSegment>())
            Sequence(segment, Add);
        foreach (var branch in all.OfType<SfcBranch>())
            Shape(branch, Add);

        foreach (var jump in all.OfType<SfcJump>())
        {
            if (jump.Target.Trim().Length == 0)
                Add(jump, "jump-target", "empty", "the jump has no target step.");
            else if (!seen.ContainsKey(jump.Target.Trim()))
                Add(jump, "jump-target", jump.Target.ToLowerInvariant(), $"the jump goes to {jump.Target}, but the chart has no step of that name.");
        }

        foreach (var transition in all.OfType<SfcTransition>())
        {
            if (transition.Condition.Trim().Length == 0 && transition.Embedded.Count == 0)
                Add(transition, "transition-condition", "empty", "the transition has an empty condition.");
        }

        foreach (var association in all.OfType<SfcActionAssociation>())
        {
            if (!PathForm.IsMatch(association.Action.Trim()))
                Add(association, "action", "form", $"the action association names '{association.Action}', which is not an action name.");
            if (SfcQualifier.Problem(association.QualifierText) is { } problem)
                Add(association, "qualifier", association.QualifierText, problem);
        }
        return found;
    }

    private static void Sequence(SfcSegment segment, Action<SfcNode, string, string, string, GraphicalRuleAction> add)
    {
        var items = segment.Elements;
        for (var i = 0; i < items.Count; i++)
        {
            var node = items[i];
            if (node is SfcJump jump)
            {
                if (i < items.Count - 1)
                    add(jump, "sequence", "after-jump", $"{items.Count - 1 - i} element(s) follow the jump to {jump.Target}; nothing after a jump is reached.", GraphicalRuleAction.Enforce);
                if (i == 0 && segment.Parent is null)
                    add(jump, "sequence", "jump-first", "the chart starts with a jump.", GraphicalRuleAction.Enforce);
                else if (i > 0 && SfcDocument.LastKind(items[i - 1]) is not ('T' or '?' or 'J'))
                    add(jump, "sequence", "jump-after-step", $"the jump to {jump.Target} follows {items[i - 1].Describe()}; a jump follows a transition.", GraphicalRuleAction.Enforce);
                continue;
            }
            if (i == 0 || items[i - 1] is SfcJump)
                continue;
            var (a, b) = (SfcDocument.LastKind(items[i - 1]), SfcDocument.FirstKind(node));
            if (a == '?' || b == '?' || a != b)
                continue;
            add(node, "sequence", a == 'S' ? "step-step" : "transition-transition", a == 'S'
                ? $"{node.Describe()} follows {items[i - 1].Describe()} with no transition between them; steps and transitions alternate."
                : $"{node.Describe()} follows {items[i - 1].Describe()} with no step between them; steps and transitions alternate.", GraphicalRuleAction.Enforce);
        }

        if (segment.Parent is not null)
            return;
        if (items.Count == 0)
        {
            add(segment, "sequence", "empty", "the chart has no elements.", GraphicalRuleAction.Enforce);
            return;
        }
        if (SfcDocument.FirstKind(items[0]) is not ('S' or '?' or 'J'))
            add(items[0], "sequence", "start", $"the chart starts with {items[0].Describe()}; it must start with a step.", GraphicalRuleAction.Enforce);
        if (items[^1] is not SfcJump && SfcDocument.LastKind(items[^1]) == 'S')
            add(items[^1], "sequence", "end", $"the chart ends with {items[^1].Describe()}; no transition leaves it.", GraphicalRuleAction.Warn);
    }

    private static void Shape(SfcBranch branch, Action<SfcNode, string, string, string, GraphicalRuleAction> add)
    {
        var segments = branch.Segments;
        var kind = branch.Parallel ? "parallel" : "alternative";
        if (segments.Count < 2)
            add(branch, "branch-shape", "count", $"the {branch.Describe()} has {segments.Count} branch(es); a branch needs at least two.", GraphicalRuleAction.Enforce);
        foreach (var segment in segments)
        {
            var items = segment.Elements;
            if (items.Count == 0)
            {
                add(segment, "branch-shape", "empty", $"{segment.Describe()} is empty.", GraphicalRuleAction.Enforce);
                continue;
            }
            var first = SfcDocument.FirstKind(items[0]);
            var last = items[^1] is SfcJump ? 'J' : SfcDocument.LastKind(items[^1]);
            var (start, ends, startName, endName) = branch.Parallel
                ? ('S', "S", "a step", "a step")
                : ('T', "TJ", "a transition", "a transition or a jump");
            if (first != '?' && first != start)
                add(segment, "branch-shape", kind + "-start", $"{segment.Describe()} starts with {items[0].Describe()}; an {kind} branch starts with {startName}.".Replace("an parallel", "a parallel"), GraphicalRuleAction.Enforce);
            if (last != '?' && !ends.Contains(last))
                add(segment, "branch-shape", kind + "-end", $"{segment.Describe()} ends with {items[^1].Describe()}; an {kind} branch ends with {endName}.".Replace("an parallel", "a parallel"), GraphicalRuleAction.Enforce);
        }
    }

    // ---- all rules ----------------------------------------------------------------------------------------------

    private static List<GraphicalViolation> Collect(XElement root)
    {
        var found = new List<GraphicalViolation>();
        var hashes = new Dictionary<XElement, string>();
        var data = Data(root);

        void Add(string rule, GraphicalRuleAction action, XElement owner, string detail, string message, string? suffix = null)
        {
            if (!hashes.TryGetValue(owner, out var hash))
                hashes[owner] = hash = ContentHash(owner);
            var where = Describe(owner);
            found.Add(new GraphicalViolation(rule, action, where.Length > 0 ? where : "body", message)
            {
                Path = (data is null ? "" : PathOf(owner, data)) + (suffix is null ? "" : "/" + suffix),
                Detail = detail,
                Content = hash,
                Subject = GraphicalViolation.SubjectOf(where),
            });
        }

        if (root.Name.LocalName != "SFC" || data is null || TypeOf(data) != "SFCImplementationObject")
        {
            Add("structure", GraphicalRuleAction.Enforce, root, "data", "the body has no XmlArchive/Data/o of type SFCImplementationObject.");
            return found;
        }
        if (root.Element("XmlArchive")?.Element("TypeList") is null)
            Add("structure", GraphicalRuleAction.Enforce, root, "typelist", "the body has no XmlArchive/TypeList.");
        if (Field(data, "Root") is { Name.LocalName: "o" } rootSegment && TypeOf(rootSegment) != "SFCSegment")
            Add("structure", GraphicalRuleAction.Enforce, rootSegment, "root-type", $"the Root field is of type {TypeOf(rootSegment)}; it must be an SFCSegment.");

        var main = SfcDocument.ReadMain(data);
        foreach (var finding in ChartFindings(main is { Type: "SFCSegment" } ? main : null, data))
            Add(finding.Rule, finding.Action, finding.Owner, finding.Detail, finding.Message);

        var nodes = main is null ? [] : SfcDocument.Walk(main).ToList();
        foreach (var node in nodes)
            CheckNode(node, Add);

        // List typing.
        foreach (var list in data.Descendants("l2"))
        {
            if (ListTypingFault(list) is { } fault)
                Add("list-typing", GraphicalRuleAction.Enforce, list.Parent ?? data, fault.Detail, fault.Message, (string?)list.Attribute("n"));
        }

        // One Id space for elements and attributes; IdParent names the owner.
        var firstId = new Dictionary<long, XElement>();
        var objects = nodes.Select(n => n.Element).Concat(nodes.SelectMany(n => n.Attributes.Select(a => a.Element))).ToList();
        foreach (var o in objects)
        {
            var idText = FieldValue(o, "Id");
            if (idText is null)
            {
                Add("ids", GraphicalRuleAction.Enforce, o, "missing", "the object has no Id.");
                continue;
            }
            if (!TryParseId(idText, out var id))
            {
                Add("ids", GraphicalRuleAction.Enforce, o, "form", $"Id is '{idText}'; it must be an integer with an L suffix (12L).");
                continue;
            }
            if (firstId.TryGetValue(id, out var earlier))
                Add("ids", GraphicalRuleAction.Enforce, o, "duplicate|" + id.ToString(CultureInfo.InvariantCulture),
                    $"Id {idText} is also used by {Describe(earlier)}; elements and attributes share one Id space.");
            else
                firstId[id] = o;

            var expected = OwnerOf(o) is { } owner ? FieldValue(owner, "Id") : "-1L";
            var idParent = FieldValue(o, "IdParent");
            if (idParent is null)
                Add("ids", GraphicalRuleAction.Enforce, o, "parent-missing", "the object has no IdParent.");
            else if (expected is not null && idParent != expected)
                Add("ids", GraphicalRuleAction.Enforce, o, "parent", $"IdParent is {idParent}, but the object belongs to {(OwnerOf(o) is { } p ? Describe(p) : "the chart")} with Id {expected}.");
        }

        CheckTypeList(root, data, (key, name, message) =>
            Add("typelist", GraphicalRuleAction.Enforce, root.Element("XmlArchive")!.Element("TypeList")!, key, message, name));
        return found;
    }

    /// <summary>The SFC element an element or attribute belongs to; null for the root segment.</summary>
    private static XElement? OwnerOf(XElement o) => o.Ancestors("o").FirstOrDefault(SfcDocument.IsNode);

    private static void CheckNode(SfcNode node, Action<string, GraphicalRuleAction, XElement, string, string, string?> add)
    {
        var element = node.Element;
        if (node is SfcUnknown)
            add("element-kind", GraphicalRuleAction.Enforce, element, node.Type, $"{node.Type} is an SFC element type the server does not know.", null);

        // What a list may hold: a segment holds steps, transitions, branches and jumps; a branch holds segments; a step holds action associations.
        if (node.Segment is { } segment && node.Kind is SfcKind.Segment or SfcKind.ActionAssociation)
            add("element-kind", GraphicalRuleAction.Enforce, element, "in-segment", $"{segment.Describe()} holds a {node.Type}; a sequence holds steps, transitions, branches and jumps.", null);
        if (node is SfcBranch && SfcDocument.InnerList(element) is { } branches)
        {
            foreach (var item in branches.Elements("o").Where(o => TypeOf(o) != "SFCSegment"))
                add("element-kind", GraphicalRuleAction.Enforce, element, "in-branch|" + TypeOf(item), $"the {node.Describe()} holds a {TypeOf(item)}; a branch holds SFCSegment items only.", null);
        }
        if (node is SfcStep step)
        {
            foreach (var action in step.Actions.Where(a => a.Kind != SfcKind.ActionAssociation))
                add("element-kind", GraphicalRuleAction.Enforce, element, "in-step|" + action.Type, $"the {step.Describe()} holds a {action.Type}; a step holds action associations only.", null);
        }

        // Fields as XAE writes them.
        if (KnownFields.TryGetValue(node.Type, out var known))
        {
            var names = element.Elements().Select(e => (string?)e.Attribute("n")).ToList();
            foreach (var name in names.Where(n => n is null || !known.Contains(n)).Distinct())
                add("fields", GraphicalRuleAction.Enforce, element, "extra|" + name, $"the {node.Type} has a field '{name ?? "(no name)"}' that XAE does not write.", null);
            foreach (var name in known.Where(k => !names.Contains(k)))
                add("fields", GraphicalRuleAction.Enforce, element, "missing|" + name, $"the {node.Type} has no field {name}.", null);
            if (node.Kind is SfcKind.Step or SfcKind.Segment or SfcKind.Branch && SfcDocument.InnerList(element) is null && names.Contains("ElementList"))
                add("fields", GraphicalRuleAction.Enforce, element, "inner-list", $"the {node.Type} has no ElementList/InnerList.", null);
        }

        // Attributes: AttributeId, a typed value in double quotes, no duplicate.
        var guids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in node.Attributes)
        {
            var at = attribute.Identifier ?? attribute.Guid;
            if (attribute.AttributeIdElement is null || !GuidForm.IsMatch(ValueOf(attribute.AttributeIdElement)))
                add("attribute", GraphicalRuleAction.Enforce, attribute.Element, "attribute-id", "the attribute has no AttributeId GUID in braces.", null);
            else if (!guids.Add(attribute.Guid))
                add("attribute", GraphicalRuleAction.Enforce, element, "duplicate|" + attribute.Guid, $"the {node.Describe()} has the attribute {at} twice.", null);
            if (attribute.ValueObject is null || attribute.ValueType is null || attribute.ValueElement is null)
            {
                add("attribute", GraphicalRuleAction.Enforce, attribute.Element, "value", $"the attribute {at} has no typed Value object with a Value field.", null);
                continue;
            }
            var raw = attribute.RawValue!;
            if (!HasForm('s', raw))
                add("attribute", GraphicalRuleAction.Enforce, attribute.Element, "quotes", $"the value {raw} of attribute {at} is not a string in double quotes.", null);
            else if (attribute.ValueType == "BoolValue" && attribute.Value is not ("TRUE" or "FALSE"))
                add("attribute", GraphicalRuleAction.Enforce, attribute.Element, "bool", $"the value {raw} of attribute {at} is not \"TRUE\" or \"FALSE\".", null);
            else if (attribute.ValueType == "EnumValue" && !IntForm.IsMatch(attribute.Value!))
                add("attribute", GraphicalRuleAction.Enforce, attribute.Element, "enum", $"the value {raw} of attribute {at} is not an enum number in quotes.", null);
        }
        if (node.Kind is SfcKind.Step or SfcKind.Transition or SfcKind.Jump or SfcKind.ActionAssociation && node.Attribute(SfcAttributeIds.Name) is null)
            add("attribute", GraphicalRuleAction.Enforce, element, "name", $"the {node.Type} has no Name attribute.", null);
        if (node.Kind == SfcKind.ActionAssociation && node.Attribute(SfcAttributeIds.Qualifier) is null)
            add("attribute", GraphicalRuleAction.Enforce, element, "qualifier", "the action association has no Qualifier attribute.", null);
    }

    /// <summary>The element for people ("step Init id 4L", "transition bA id 16L", "attribute Name of step Init id 4L").</summary>
    internal static string DescribeElement(XElement o) => Describe(o);

    private static string Describe(XElement o)
    {
        if (o.Name.LocalName == "TypeList")
            return "TypeList";
        if (SfcDocument.IsNode(o))
        {
            var node = SfcDocument.Build(o, null);
            var text = node switch
            {
                SfcStep s => $"step {s.Name}",
                SfcTransition tr => $"transition {(tr.Condition.Length > 40 ? tr.Condition[..40] + "..." : tr.Condition)}",
                SfcJump j => $"jump to {j.Target}",
                SfcActionAssociation a => $"action {a.Action}",
                SfcBranch b => b.Parallel ? "parallel branch" : "alternative branch",
                SfcSegment => o.Ancestors("o").Any(SfcDocument.IsNode) ? "branch segment" : "root sequence",
                _ => node.Type,
            };
            return node.Id is { } id ? $"{text} id {id}" : text;
        }
        if (TypeOf(o) == "SFCAttribute" || o.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "Attributes")
        {
            var attribute = new SfcAttribute(o);
            var owner = OwnerOf(o);
            return $"attribute {attribute.Identifier ?? attribute.Guid}{(owner is null ? "" : " of " + Describe(owner))}";
        }
        return TypeOf(o) is { } t ? t : $"<{o.Name.LocalName}>";
    }

    // ---- removal guard ------------------------------------------------------------------------------------------

    private static GraphicalRemovalReport Removal(XElement? oldRoot, XElement newRoot, int? allowRemoval)
    {
        if (oldRoot is null || Data(oldRoot) is not { } oldData || Data(newRoot) is not { } newData)
            return GraphicalRemovalReport.From(0, [], [], allowRemoval);
        var before = Measure(oldData);
        var after = Measure(newData);
        var afterIds = after.Values.SelectMany(l => l).Where(e => e.Id is not null).Select(e => e.Id!).ToHashSet(StringComparer.Ordinal);
        var items = new List<string>();
        var count = 0;
        foreach (var (kind, entries) in before)
        {
            // By Id: an element whose Id is gone is removed, also when another element of its kind was added.
            // Elements without an Id are compared by name.
            var lost = entries.Where(e => e.Id is not null && !afterIds.Contains(e.Id)).Select(e => e.Name).ToList();
            var now = after.TryGetValue(kind, out var a) ? a : [];
            lost.AddRange(GraphicalRemovalReport.Lost(entries.Where(e => e.Id is null).Select(e => e.Name), now.Where(e => e.Id is null).Select(e => e.Name)));
            if (lost.Count == 0)
                continue;
            count += lost.Count;
            items.Add($"{lost.Count} {kind} no longer there: {GraphicalRemovalReport.Names(lost)}");
        }
        return GraphicalRemovalReport.From(count, items, [], allowRemoval);
    }

    /// <summary>The elements and embedded bodies by kind; an embedded body has the Id of its element and its field.</summary>
    private static Dictionary<string, List<(string? Id, string Name)>> Measure(XElement data)
    {
        var result = new Dictionary<string, List<(string? Id, string Name)>>(StringComparer.Ordinal)
        {
            ["steps"] = [], ["transitions"] = [], ["jumps"] = [], ["branches"] = [], ["action associations"] = [], ["embedded bodies"] = [],
        };
        if (SfcDocument.ReadMain(data) is not { } main)
            return result;
        foreach (var node in SfcDocument.Walk(main))
        {
            switch (node)
            {
                case SfcStep s: result["steps"].Add((s.Id, s.Name)); break;
                case SfcTransition t: result["transitions"].Add((t.Id, t.Condition)); break;
                case SfcJump j: result["jumps"].Add((j.Id, "to " + j.Target)); break;
                case SfcBranch b: result["branches"].Add((b.Id, b.Parallel ? "parallel" : "alternative")); break;
                case SfcActionAssociation a: result["action associations"].Add((a.Id, $"{a.Action} on {a.Parent?.Name}")); break;
            }
            foreach (var field in EmbeddedBodies(node).Keys)
                result["embedded bodies"].Add((node.Id is null ? null : node.Id + "/" + field, $"{field} of {node.Describe()}"));
        }
        return result;
    }

    // ---- TypeList -----------------------------------------------------------------------------------------------

    /// <summary>
    /// The types an SFC body uses: every t, cet, ckt and cvt, and the primitive type of every value without a t by
    /// its form (true/false Boolean, 12L Int64, a quoted string String, a GUID Guid, an integer Int32).
    /// </summary>
    public static SortedSet<string> RequiredTypes(XElement data)
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var element in data.DescendantsAndSelf())
        {
            foreach (var name in new[] { "t", "cet", "ckt", "cvt" })
            {
                if ((string?)element.Attribute(name) is { Length: > 0 } type)
                    types.Add(type);
            }
            if (element.Name.LocalName != "v" || element.Attribute("t") is not null)
                continue;
            var value = ValueOf(element);
            string? primitive = value switch
            {
                "true" or "false" => "Boolean",
                _ when TryParseId(value, out _) => "Int64",
                _ when HasForm('s', value) => "String",
                _ when GuidForm.IsMatch(value) => "Guid",
                _ when IntForm.IsMatch(value) => "Int32",
                _ => null,
            };
            if (primitive is not null)
                types.Add(primitive);
        }
        return types;
    }

    private static void CheckTypeList(XElement root, XElement data, Action<string, string, string> add)
    {
        var typeList = root.Element("XmlArchive")?.Element("TypeList");
        if (typeList is null)
            return;
        var required = RequiredTypes(data);
        var entries = typeList.Elements("Type").Select(t => ((string?)t.Attribute("n") ?? "", ValueOf(t).Trim())).ToList();
        foreach (var group in entries.GroupBy(e => e.Item1).Where(g => g.Count() > 1))
            add($"duplicate|{group.Key}", group.Key, $"the TypeList names type '{group.Key}' {group.Count()} times; one entry per type.");
        foreach (var (name, guid) in entries.DistinctBy(e => e.Item1))
        {
            if (!ArchiveTypeCatalog.TryGetGuid(name, out var expected))
                add($"unknown|{name}", name, $"type '{name}' is not in the type catalog; the server cannot check or repair it.");
            else if (!string.Equals(expected, guid, StringComparison.OrdinalIgnoreCase))
                add($"guid|{name}|{guid}", name, $"type '{name}' has GUID {guid}; TwinCAT writes {expected}.");
            if (!required.Contains(name))
                add($"extra|{name}", name, $"the TypeList has type '{name}', which the body does not use.");
        }
        foreach (var name in required.Where(r => entries.All(e => e.Item1 != r)))
            add($"missing|{name}", name, $"type '{name}' is used but not in the TypeList.");
    }
}
