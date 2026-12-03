using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// Checks FBD/LD bodies (TwinCAT's NWL archive) before they are written, repairs what the server can derive, and
/// guards against silent removal. The rules come from about 560 bodies written by TwinCAT 3.1 (see the hardening
/// plan, section 4.2): field sets per archive type, list typing, the TypeList, lexical forms, unique Ids, demux
/// references, and the parallel lists of a box.
///
/// The check is differential: the rules run on the stored body and on the new one, and only violations the edit
/// introduces are refused. A body TwinCAT wrote with a known oddity (an InputFlags list one longer than the inputs,
/// Id -1L on IL lines, a duplicate label) can still be edited elsewhere.
///
/// Repairs touch only inserted or changed networks: list typing re-derived, Ids that are already used elsewhere in
/// the body renumbered, demux VarIds that collide remapped, BranchCounter raised, TypeList entries added, removed
/// or corrected from <see cref="ArchiveTypeCatalog"/>. Each repair is listed in the result.
/// </summary>
public static class NwlValidator
{
    /// <summary>Lexical class of each value field (see <see cref="GraphicalRules.HasForm"/>).</summary>
    internal static readonly Dictionary<string, char> FieldClasses = new(StringComparer.Ordinal)
    {
        ["Boolean"] = 'b', ["ContainsExtensibleInputs"] = 'b', ["EN"] = 'b', ["ENO"] = 'b', ["Extensible"] = 'b', ["FBDValid"] = 'b',
        ["Fixed"] = 'b', ["ILActive"] = 'b', ["ILValid"] = 'b', ["IsInstance"] = 'b', ["LValue"] = 'b', ["OutCommented"] = 'b',
        ["ProvidesSTSnippet"] = 'b', ["ValidIds"] = 'b',
        ["BranchCounter"] = 'i', ["Flags"] = 'i', ["VarId"] = 'i',
        ["Id"] = 'l',
        ["Address"] = 's', ["BoxType"] = 's', ["Comment"] = 's', ["DefaultViewMode"] = 's', ["Label"] = 's', ["NetworkListComment"] = 's',
        ["Operand"] = 's', ["Operator"] = 's', ["Postfix"] = 's', ["Prefix"] = 's', ["SymbolComment"] = 's', ["Text"] = 's', ["Title"] = 's',
        ["Type"] = 's',
        ["CallType"] = 'w', ["Mode"] = 'w',
    };

    /// <summary>The fields each archive type has (a null field, &lt;n n="..."/&gt;, counts as present).</summary>
    private static readonly Dictionary<string, string[]> FieldSets = new(StringComparer.Ordinal)
    {
        ["NWLImplementationObject"] = ["BranchCounter", "DefaultViewMode", "NetworkList", "NetworkListComment", "ValidIds"],
        ["Network"] = ["Comment", "Connectors", "FBDValid", "ILActive", "ILLines", "ILValid", "Id", "Label", "NetworkItems", "OutCommented", "Title"],
        ["BoxTreeAssign"] = ["Flags", "Id", "OutputItems", "RValue"],
        ["BoxTreeBox"] = ["BoxType", "CallType", "ContainsExtensibleInputs", "EN", "ENO", "Flags", "Id", "InputFlags", "InputItems", "InputParam",
            "Instance", "OutputItems", "OutputParam", "ProvidesSTSnippet", "STSnippet"],
        ["BoxTreeDemux"] = ["Id", "Input", "VarId"],
        ["BoxTreeOperand"] = ["Id", "Operand"],
        ["BoxTreeParallel"] = ["Id", "Input", "Mode", "Trees"],
        ["BoxTreeTerminator"] = ["Flags", "Id", "Input"],
        ["Flags"] = ["Extensible", "Fixed", "Flags"],
        ["ILStatement"] = ["Id", "Operand", "Operator", "Postfix", "Prefix"],
        ["Operand"] = ["Address", "Boolean", "Comment", "Flags", "Id", "IsInstance", "LValue", "Operand", "SymbolComment", "Type"],
        ["OutputItemList"] = ["OutputItems"],
        ["ParamList"] = ["Names", "Types"],
        ["STImplementationObject"] = ["TextDocument"],
        ["STSnippet"] = ["Id", "STSnippet"],
        ["TextDocument"] = ["TextLines"],
    };

    private static readonly string[] TreeNodes = ["BoxTreeAssign", "BoxTreeBox", "BoxTreeDemux", "BoxTreeOperand", "BoxTreeParallel", "BoxTreeTerminator"];

    /// <summary>Operator call types and the box type TwinCAT stores with each.</summary>
    private static readonly Dictionary<string, string> OperatorBoxTypes = new(StringComparer.Ordinal)
    {
        ["And"] = "AND", ["Or"] = "OR", ["Xor"] = "XOR", ["Not"] = "NOT", ["Sel"] = "SEL", ["Mux"] = "MUX", ["Move"] = "MOVE", ["Limit"] = "LIMIT",
        ["Max"] = "MAX", ["Min"] = "MIN", ["Abs"] = "ABS", ["Add"] = "ADD", ["Plus"] = "+", ["Sub"] = "SUB", ["Minus"] = "-", ["Mul"] = "MUL",
        ["Times"] = "*", ["Div"] = "DIV", ["Divide"] = "/", ["Equal"] = "=", ["Eq"] = "EQ", ["NotEqual"] = "<>", ["Ne"] = "NE",
        ["Greater"] = ">", ["Gt"] = "GT", ["Less"] = "<", ["Lt"] = "LT", ["GreaterEqual"] = ">=", ["Ge"] = "GE", ["LessEqual"] = "<=", ["Le"] = "LE",
    };

    private static readonly HashSet<string> CallTypes = new(StringComparer.Ordinal) { "FunctionBlock", "Function", "Program", "Action", "Method", "Conversion", "None" };

    /// <summary>Ids from 1 to this value are checked for uniqueness; -1L and the sentinels at the top of the range are not.</summary>
    private const long MaxCheckedId = 1_000_000_000;

    // ---- public entry points --------------------------------------------------------------------------------

    /// <summary>Every rule the body breaks, networks keyed by their position. Throws <see cref="XmlException"/> for text that is not XML.</summary>
    /// <param name="build">The TwinCAT build the body is for (4024, 4026); null when unknown. Some rules depend on it (docs/GRAPHICAL_PROBES.md, section 14).</param>
    public static IReadOnlyList<GraphicalViolation> Validate(string body, int? build = null) => Collect(GraphicalXml.Parse(body), i => $"n{i + 1}", build);

    /// <summary>
    /// Checks an edit: repairs the new body where the edit inserted or changed something, validates the stored and the
    /// repaired body, and counts removals. <paramref name="scope"/> tells which network a network operation named;
    /// without it (a whole-body write) the networks are matched by content.
    /// </summary>
    /// <param name="build">The TwinCAT build the write goes to (4024, 4026); null when unknown, and build-dependent rules then take the safe side.</param>
    public static GraphicalCheckResult Check(string? previousBody, string newBody, GraphicalEditScope? scope = null, int? allowRemoval = null, int? build = null)
    {
        var newRoot = GraphicalXml.Parse(newBody);
        XElement? oldRoot = null;
        if (previousBody is not null)
        {
            try
            {
                var parsed = GraphicalXml.Parse(previousBody);
                if (parsed.Name.LocalName == "NWL")
                    oldRoot = parsed;
            }
            catch (XmlException) { }
        }

        var oldNets = Networks(oldRoot);
        var newNets = Networks(newRoot);
        var alignment = Align(oldNets, newNets, scope);

        var repairs = new List<string>();
        RepairNetworks(newRoot, oldRoot, oldNets, newNets, alignment, repairs);
        if (Data(newRoot) is { } newData && newRoot.Element("XmlArchive")?.Element("TypeList") is not null)
        {
            var oldKeys = new HashSet<string>(StringComparer.Ordinal);
            if (oldRoot is not null && Data(oldRoot) is { } oldData)
                CheckTypeList(oldRoot, oldData, FieldClasses, (key, _, _) => oldKeys.Add(key));
            var newKeys = new List<string>();
            CheckTypeList(newRoot, newData, FieldClasses, (key, _, _) => newKeys.Add(key));
            repairs.AddRange(RepairTypeList(newRoot, newKeys.Where(k => !oldKeys.Contains(k))));
        }

        var body = repairs.Count > 0 ? GraphicalXml.Serialize(newRoot) : newBody;
        var before = oldRoot is null ? [] : Collect(oldRoot, i => $"n{i + 1}", build);
        var after = Collect(newRoot, j => alignment.NewToOld[j] is { } o ? $"n{o + 1}" : $"new{j + 1}", build);
        var removal = Removal(oldNets, newNets, alignment, scope, allowRemoval);
        var result = GraphicalRules.Result(body, before, after, repairs, removal);
        var retyped = BoxTypeChanges(oldNets, newNets, alignment);
        return retyped.Count == 0 ? result : result with { Refused = [.. result.Refused, .. retyped] };
    }

    /// <summary>
    /// A box that keeps its Id but shows another BoxType. XAE never refills Instance.Type or the pin lists, so a
    /// changed type with the old pins and cache is a box the compiler reads with the wrong interface. The change
    /// goes through edit_plc_network_elements change_fb_type, which rebuilds the box (with a new Id).
    /// </summary>
    private static List<GraphicalViolation> BoxTypeChanges(List<XElement> oldNets, List<XElement> newNets, Alignment alignment)
    {
        var found = new List<GraphicalViolation>();
        for (var j = 0; j < newNets.Count; j++)
        {
            if (alignment.Kind[j] != NetworkMatch.Changed || alignment.NewToOld[j] is not { } o)
                continue;
            var oldBoxes = new Dictionary<long, (string Type, bool Call)>();
            foreach (var box in oldNets[o].Descendants("o").Where(b => TypeOf(b) == "BoxTreeBox"))
            {
                if (IdOf(box) is { } id and >= 1 and <= MaxCheckedId)
                    oldBoxes.TryAdd(id, (Unquote(FieldValue(box, "BoxType")).Trim(), IsCall(box)));
            }
            foreach (var box in newNets[j].Descendants("o").Where(b => TypeOf(b) == "BoxTreeBox"))
            {
                if (IdOf(box) is not { } id || !oldBoxes.TryGetValue(id, out var old))
                    continue;
                var newType = Unquote(FieldValue(box, "BoxType")).Trim();
                // Operators (AND, OR, ADD ...) have no instance and no declared pins; only calls carry an interface.
                if (string.Equals(old.Type, newType, StringComparison.OrdinalIgnoreCase) || !(old.Call || IsCall(box)))
                    continue;
                found.Add(new GraphicalViolation("box-type", GraphicalRuleAction.Enforce, $"network {j + 1}{TitleOf(newNets[j])}, box {newType} id {id}L",
                    $"the box type changed from {old.Type} to {newType} on the same box. XAE does not rebuild Instance.Type or the pin lists, so the box would keep " +
                    "the old interface. Use edit_plc_network_elements with change_fb_type for a function block, or write the call as a new box with a new Id.")
                {
                    Scope = $"new{j + 1}",
                    Detail = id.ToString(CultureInfo.InvariantCulture),
                });
            }
        }
        return found;

        static bool IsCall(XElement box)
            => Unquote(FieldValue(box, "CallType")).Trim() is var callType
               && (callType.Equals("FunctionBlock", StringComparison.OrdinalIgnoreCase) || callType.Equals("Function", StringComparison.OrdinalIgnoreCase));
    }

    // ---- alignment ------------------------------------------------------------------------------------------

    internal enum NetworkMatch { Unchanged, Changed, Inserted }

    /// <summary>For each new network, the old network it continues (0-based) and how; the old networks that are gone.</summary>
    internal sealed record Alignment(int?[] NewToOld, NetworkMatch[] Kind, List<int> Deleted);

    internal static Alignment Align(List<XElement> oldNets, List<XElement> newNets, GraphicalEditScope? scope)
    {
        var oldHash = oldNets.Select(StrictHash).ToList();
        var newHash = newNets.Select(StrictHash).ToList();

        if (scope is not null && FromScope() is { } byScope)
            return byScope;

        var lcs = ByContent();
        if (oldNets.Count != newNets.Count)
            return lcs;
        // A pure reorder costs 0 by content (every network is matched or moved), so it is never read as a removal.
        var positional = Build(Enumerable.Range(0, newNets.Count).Select(i => (int?)i).ToArray(), []);
        return Cost(positional) < Cost(lcs) ? positional : lcs;

        static int Cost(Alignment a) => a.Kind.Count(k => k != NetworkMatch.Unchanged) + a.Deleted.Count;

        Alignment Build(int?[] newToOld, List<int> deleted)
        {
            var kind = newToOld.Select((o, j) => o is null ? NetworkMatch.Inserted
                : oldHash[o.Value] == newHash[j] ? NetworkMatch.Unchanged : NetworkMatch.Changed).ToArray();
            return new Alignment(newToOld, kind, deleted);
        }

        Alignment? FromScope()
        {
            var k = scope.Network - 1;
            switch (scope.Operation)
            {
                case "replace" when oldNets.Count == newNets.Count && k >= 0 && k < oldNets.Count:
                    return Build(Enumerable.Range(0, newNets.Count).Select(i => (int?)i).ToArray(), []);
                case "insert" when newNets.Count == oldNets.Count + 1 && k >= 0 && k < newNets.Count:
                    return Build(Enumerable.Range(0, newNets.Count).Select(i => i < k ? i : i == k ? (int?)null : i - 1).ToArray(), []);
                case "delete" when newNets.Count == oldNets.Count - 1 && k >= 0 && k < oldNets.Count:
                    return Build(Enumerable.Range(0, newNets.Count).Select(i => (int?)(i < k ? i : i + 1)).ToArray(), [k]);
                default:
                    return null;
            }
        }

        Alignment ByContent()
        {
            int n = oldNets.Count, m = newNets.Count;
            var table = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                table[i, j] = oldHash[i] == newHash[j] ? table[i + 1, j + 1] + 1 : Math.Max(table[i + 1, j], table[i, j + 1]);

            var pairs = new List<(int Old, int New)>();
            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (oldHash[i] == newHash[j]) { pairs.Add((i, j)); i++; j++; }
                else if (table[i + 1, j] >= table[i, j + 1]) i++;
                else j++;
            }

            // A network outside the common sequence whose content is unchanged moved: it keeps its old network.
            var newToOld = new int?[m];
            var movedOld = new HashSet<int>();
            var movedNew = new HashSet<int>();
            var matchedOld = pairs.Select(p => p.Old).ToHashSet();
            var matchedNew = pairs.Select(p => p.New).ToHashSet();
            for (var j = 0; j < m; j++)
            {
                if (matchedNew.Contains(j))
                    continue;
                for (var i = 0; i < n; i++)
                {
                    if (matchedOld.Contains(i) || movedOld.Contains(i) || oldHash[i] != newHash[j])
                        continue;
                    newToOld[j] = i;
                    movedOld.Add(i);
                    movedNew.Add(j);
                    break;
                }
            }

            // Between two matched networks, the other unmatched old and new ones are paired in order (changed); the
            // rest of the old ones are deleted, the rest of the new ones inserted.
            var deleted = new List<int>();
            var (lastOld, lastNew) = (-1, -1);
            foreach (var (o, nw) in pairs.Append((n, m)))
            {
                var olds = Enumerable.Range(lastOld + 1, o - lastOld - 1).Where(i => !movedOld.Contains(i)).ToList();
                var news = Enumerable.Range(lastNew + 1, nw - lastNew - 1).Where(j => !movedNew.Contains(j)).ToList();
                for (var x = 0; x < Math.Min(olds.Count, news.Count); x++)
                    newToOld[news[x]] = olds[x];
                deleted.AddRange(olds.Skip(news.Count));
                if (nw < m)
                    newToOld[nw] = o;
                (lastOld, lastNew) = (o, nw);
            }
            return Build(newToOld, deleted);
        }
    }

    // ---- repairs --------------------------------------------------------------------------------------------

    private static void RepairNetworks(XElement newRoot, XElement? oldRoot, List<XElement> oldNets, List<XElement> newNets, Alignment alignment, List<string> repairs)
    {
        var touched = Enumerable.Range(0, newNets.Count).Where(j => alignment.Kind[j] != NetworkMatch.Unchanged).ToList();
        if (touched.Count == 0)
            return;

        // List typing.
        foreach (var j in touched)
        {
            if (RepairListTyping(newNets[j]) is var lists and > 0)
                repairs.Add($"network {j + 1}: list typing set the way TwinCAT writes it on {lists} list(s).");
        }

        // Ids already used elsewhere in the body.
        var elementIds = new Dictionary<long, int>();
        long max = 0;
        foreach (var (id, _, isNetwork) in IdValues(newRoot).Concat(oldRoot is null ? [] : IdValues(oldRoot)))
            max = Math.Max(max, id);
        foreach (var (id, _, isNetwork) in IdValues(newRoot))
        {
            if (!isNetwork)
                elementIds[id] = elementIds.GetValueOrDefault(id) + 1;
        }
        foreach (var j in touched)
        {
            var network = newNets[j];
            var old = alignment.NewToOld[j] is { } o ? oldNets[o] : null;
            var allowed = new Dictionary<long, int>();
            if (old is not null)
            {
                foreach (var (id, _, isNetwork) in IdValues(old).Where(x => !x.IsNetwork))
                    allowed[id] = allowed.GetValueOrDefault(id) + 1;
            }
            var seen = new Dictionary<long, int>();
            var renumbered = new List<string>();
            // An element the old network holds unchanged keeps its Id first; a new element that reuses it gets a new one.
            var kept = old is null ? [] : IdValues(old).Where(x => !x.IsNetwork).Select(x => (x.Id, StrictHash(x.Value.Parent!))).ToList();
            var ordered = IdValues(network).ToList();
            var first = ordered.Where(x => !x.IsNetwork && kept.Remove((x.Id, StrictHash(x.Value.Parent!)))).ToList();
            foreach (var (id, value, isNetwork) in first.Concat(ordered.Except(first)).ToList())
            {
                if (isNetwork)
                {
                    var others = newNets.Where((n, i) => i != j && IdOf(n) == id).Any();
                    if (others && (old is null || IdOf(old) != id))
                    {
                        value.Value = $"{++max}L";
                        renumbered.Add($"network Id {id}L to {max}L");
                    }
                    continue;
                }
                seen[id] = seen.GetValueOrDefault(id) + 1;
                if (seen[id] <= allowed.GetValueOrDefault(id) || elementIds.GetValueOrDefault(id) <= 1)
                    continue;
                value.Value = $"{++max}L";
                elementIds[id]--;
                elementIds[max] = 1;
                renumbered.Add($"{id}L to {max}L");
            }
            if (renumbered.Count > 0)
                repairs.Add($"network {j + 1}: {renumbered.Count} Id(s) already used elsewhere in the body got new values ({string.Join(", ", renumbered.Take(8))}{(renumbered.Count > 8 ? ", ..." : "")}).");
        }

        // Demux VarIds defined in another network, and the counter that allocates them.
        var data = Data(newRoot);
        var counterField = Field(data, "BranchCounter");
        var counter = counterField is { Name.LocalName: "v" } && int.TryParse(ValueOf(counterField), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var c) ? c : 0;
        var maxVar = Math.Max(counter, Demuxes(newRoot).Select(d => d.VarId ?? 0).DefaultIfEmpty(0).Max());
        foreach (var j in touched)
        {
            var old = alignment.NewToOld[j] is { } o ? oldNets[o] : null;
            var oldDefs = old is null ? [] : Demuxes(old).Where(d => d.Definition && d.VarId is not null).Select(d => d.VarId!.Value).ToHashSet();
            var elsewhere = newNets.Where((_, i) => i != j).SelectMany(Demuxes).Where(d => d.Definition && d.VarId is not null).Select(d => d.VarId!.Value).ToHashSet();
            var defined = new HashSet<int>();
            var remap = new Dictionary<int, int>();
            var changes = new List<string>();
            foreach (var demux in Demuxes(newNets[j]))
            {
                if (demux.VarId is not { } x)
                    continue;
                if (demux.Definition)
                {
                    if (!oldDefs.Contains(x) && (elsewhere.Contains(x) || defined.Contains(x)))
                    {
                        remap[x] = ++maxVar;
                        demux.Field!.Value = maxVar.ToString(CultureInfo.InvariantCulture);
                        changes.Add($"{x} to {maxVar}");
                    }
                    else
                    {
                        remap.Remove(x);
                    }
                    defined.Add(x);
                }
                else if (remap.TryGetValue(x, out var y))
                {
                    demux.Field!.Value = y.ToString(CultureInfo.InvariantCulture);
                }
            }
            if (changes.Count > 0)
                repairs.Add($"network {j + 1}: demux VarId(s) defined in another network were given new values ({string.Join(", ", changes)}).");
        }

        var newMax = Demuxes(newRoot).Select(d => d.VarId ?? 0).DefaultIfEmpty(0).Max();
        if (counterField is { Name.LocalName: "v" } && newMax > counter)
        {
            var oldCounterOk = true;
            if (oldRoot is not null && Field(Data(oldRoot), "BranchCounter") is { Name.LocalName: "v" } oldCounter &&
                int.TryParse(ValueOf(oldCounter), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var oc))
                oldCounterOk = oc >= Demuxes(oldRoot).Select(d => d.VarId ?? 0).DefaultIfEmpty(0).Max();
            if (oldCounterOk)
            {
                counterField.Value = newMax.ToString(CultureInfo.InvariantCulture);
                repairs.Add($"BranchCounter raised from {counter} to {newMax} to cover the demux VarIds.");
            }
        }
    }

    private static long? IdOf(XElement o)
        => FieldValue(o, "Id") is { } v && TryParseId(v, out var id) ? id : null;

    /// <summary>Every in-range Id under <paramref name="part"/>: its value, the value element and whether it is a network's own Id.</summary>
    private static IEnumerable<(long Id, XElement Value, bool IsNetwork)> IdValues(XElement part)
    {
        foreach (var v in part.Descendants("v"))
        {
            if ((string?)v.Attribute("n") != "Id" || v.Parent is not { Name.LocalName: "o" } owner)
                continue;
            if (!TryParseId(ValueOf(v), out var id) || id < 1 || id > MaxCheckedId)
                continue;
            yield return (id, v, TypeOf(owner) == "Network");
        }
    }

    private sealed record Demux(XElement Element, bool Definition, int? VarId, XElement? Field);

    private static IEnumerable<Demux> Demuxes(XElement part)
    {
        foreach (var o in part.Descendants("o").Where(o => TypeOf(o) == "BoxTreeDemux"))
        {
            var field = Field(o, "VarId");
            int? varId = field is { Name.LocalName: "v" } && int.TryParse(ValueOf(field), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) ? x : null;
            yield return new Demux(o, Field(o, "Input") is { Name.LocalName: "o" }, varId, field);
        }
    }

    // ---- removal guard --------------------------------------------------------------------------------------

    private static GraphicalRemovalReport Removal(List<XElement> oldNets, List<XElement> newNets, Alignment alignment, GraphicalEditScope? scope, int? allowRemoval)
    {
        var count = 0;
        var items = new List<string>();
        var requested = new List<string>();
        foreach (var d in alignment.Deleted)
        {
            var m = Measure(oldNets[d]);
            var text = $"network {d + 1}{TitleOf(oldNets[d])} (numbered before the edit) with {m.Boxes.Count} box(es) and {m.Operands.Count} operand(s)" +
                       (m.Operands.Count(n => n.Length > 0) > 0 ? $" ({GraphicalRemovalReport.Names(m.Operands.Where(n => n.Length > 0).ToList())})" : "");
            if (scope is { Operation: "delete" } && scope.Network - 1 == d)
            {
                requested.Add(text);
            }
            else
            {
                count++;
                items.Add(text);
            }
        }

        for (var j = 0; j < newNets.Count; j++)
        {
            if (alignment.Kind[j] != NetworkMatch.Changed)
                continue;
            var before = Measure(oldNets[alignment.NewToOld[j]!.Value]);
            var after = Measure(newNets[j]);
            var parts = new List<string>();
            var boxDrop = Math.Max(0, before.Boxes.Count - after.Boxes.Count);
            var operandDrop = Math.Max(0, before.Operands.Count - after.Operands.Count);
            if (operandDrop > 0)
            {
                var gone = GraphicalRemovalReport.Lost(before.Operands, after.Operands).Where(n => n.Length > 0).ToList();
                parts.Add($"{before.Operands.Count} -> {after.Operands.Count} operands{(gone.Count > 0 ? $" (no longer there: {GraphicalRemovalReport.Names(gone)})" : "")}");
            }
            if (boxDrop > 0)
            {
                var gone = GraphicalRemovalReport.Lost(before.Boxes, after.Boxes);
                parts.Add($"{before.Boxes.Count} -> {after.Boxes.Count} boxes (no longer there: {GraphicalRemovalReport.Names(gone)})");
            }
            var shorter = before.Inputs.Where(b => after.Inputs.TryGetValue(b.Key, out var now) && now.Count < b.Value.Count).ToList();
            foreach (var (path, (name, inputs)) in shorter)
                parts.Add($"box {name} at {path}: {inputs} -> {after.Inputs[path].Count} inputs");
            var lostFlags = LostFlags(before.Flags, after.Flags);
            if (lostFlags.Count > 0)
                parts.Add($"no longer there: {GraphicalRemovalReport.Names(lostFlags)}");
            var cutTexts = TextCuts(oldNets[alignment.NewToOld[j]!.Value], newNets[j]);
            parts.AddRange(cutTexts);
            if (parts.Count == 0)
                continue;
            count += boxDrop + operandDrop + shorter.Count + lostFlags.Count + cutTexts.Count;
            items.Add($"network {j + 1}{TitleOf(newNets[j])}: {string.Join("; ", parts)}");
        }
        return GraphicalRemovalReport.From(count, items, requested, allowRemoval);
    }

    /// <summary>One meaning of a flag value, with the element it acts on (its Id; for an InputFlags entry the item that feeds the input).</summary>
    private sealed record FlagUse(string Text, string? Owner);

    private sealed record Measures(List<string> Boxes, List<string> Operands, Dictionary<string, (string Name, int Count)> Inputs, List<FlagUse> Flags);

    /// <summary>
    /// The flags that are gone. A flag is kept when the same meaning is on an element with the same name (the body
    /// was rewritten with new Ids), or when the element it acted on (same Id) still has a flag: a renamed operand, a
    /// jump to a renamed label, a set coil made a reset coil or a negation made an edge is a change, not a removal.
    /// </summary>
    private static List<string> LostFlags(List<FlagUse> before, List<FlagUse> after)
    {
        var left = after.ToList();
        var rest = new List<FlagUse>();
        foreach (var flag in before)
        {
            var i = left.FindIndex(a => a.Text == flag.Text);
            if (i >= 0) left.RemoveAt(i);
            else rest.Add(flag);
        }
        var lost = new List<string>();
        foreach (var flag in rest)
        {
            var i = flag.Owner is null ? -1 : left.FindIndex(a => a.Owner == flag.Owner);
            if (i >= 0) left.RemoveAt(i);
            else lost.Add(flag.Text);
        }
        return lost;
    }

    /// <summary>The Id of the element a Flags object acts on.</summary>
    private static string? FlagOwnerId(XElement flagsObject)
    {
        if (flagsObject.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "InputFlags" && list.Parent is { } box)
        {
            var index = list.Elements().TakeWhile(e => e != flagsObject).Count();
            var item = Field(box, "InputItems")?.Elements().ElementAtOrDefault(index);
            var feeder = item is not null && TypeOf(item) == "BoxTreeOperand" && Field(item, "Operand") is { Name.LocalName: "o" } operand ? operand : item;
            return feeder is null ? null : FieldValue(feeder, "Id");
        }
        return flagsObject.Parent is { } owner ? FieldValue(owner, "Id") : null;
    }

    private static Measures Measure(XElement network)
    {
        var boxes = new List<string>();
        var operands = new List<string>();
        var inputs = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        var flags = new List<FlagUse>();
        foreach (var o in network.Descendants("o"))
        {
            switch (TypeOf(o))
            {
                case "BoxTreeBox":
                    var name = BoxName(o);
                    boxes.Add(name);
                    inputs[PathOf(o, network)] = (name, Field(o, "InputItems")?.Elements().Count() ?? 0);
                    break;
                case "Operand" when (string?)o.Attribute("n") != "Instance":
                    operands.Add(Unquote(FieldValue(o, "Operand")).Trim());
                    break;
                case "Flags" when FlagsValue(o) is var value and not 0 && FlagOwner(o, network) is { } owner:
                    var ownerId = FlagOwnerId(o);
                    flags.AddRange(FlagMeanings(value, o).Select(meaning => new FlagUse($"{meaning} on {owner}", ownerId)));
                    break;
            }
        }
        return new Measures(boxes, operands, inputs, flags);
    }

    /// <summary>What a Flags object belongs to, for the removal report: an operand by name, a box, an input of a box, an assignment.</summary>
    private static string? FlagOwner(XElement flagsObject, XElement network)
    {
        if (flagsObject.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "InputFlags" && list.Parent is { } box)
            return $"input {list.Elements().TakeWhile(e => e != flagsObject).Count() + 1} of box {BoxName(box)}";
        return flagsObject.Parent switch
        {
            { } operand when TypeOf(operand) == "Operand" => Unquote(FieldValue(operand, "Operand")).Trim() is { Length: > 0 } name ? name : "an open operand",
            { } node when TypeOf(node) == "BoxTreeBox" => $"box {BoxName(node)}",
            { } assign when TypeOf(assign) == "BoxTreeAssign" => $"assignment at {PathOf(assign, network)}",
            _ => null,
        };
    }

    /// <summary>The meanings a flag value carries (bits TwinCAT ignores are left out).</summary>
    private static IEnumerable<string> FlagMeanings(int flags, XElement flagsObject)
    {
        switch (flags & NwlFlags.ModifierMask)
        {
            case NwlFlags.Negated: yield return "negation"; break;
            case NwlFlags.Set: yield return "set"; break;
            case NwlFlags.Reset: yield return "reset"; break;
        }
        if (IsCoilFlags(flagsObject))
        {
            if ((flags & NwlFlags.Jump) != 0) yield return "jump";
            if ((flags & NwlFlags.Return) != 0) yield return "return";
        }
        if ((flags & NwlFlags.RisingEdgeBit) != 0) yield return "rising edge";
        if ((flags & NwlFlags.FallingEdgeBit) != 0) yield return "falling edge";
        if ((flags & ~NwlFlags.KnownBits) is var unknown and not 0) yield return $"flag bits {unknown}";
    }

    /// <summary>A title, comment or label that the edit cleared, or a comment cut to less than half of its length.</summary>
    private static List<string> TextCuts(XElement before, XElement after)
    {
        var cuts = new List<string>();
        foreach (var field in new[] { "Title", "Comment", "Label" })
        {
            var old = Unquote(FieldValue(before, field)).Trim();
            var now = Unquote(FieldValue(after, field)).Trim();
            if (old.Length == 0 || old == now)
                continue;
            if (now.Length == 0)
                cuts.Add($"{field.ToLowerInvariant()} '{Shorten(old)}' cleared");
            else if (field == "Comment" && now.Length * 2 < old.Length && old.Length - now.Length >= 20)
                cuts.Add($"comment cut from {old.Length} to {now.Length} characters");
        }
        return cuts;
    }

    private static string BoxName(XElement box)
    {
        var instance = Unquote(FieldValue(Field(box, "Instance"), "Operand")).Trim();
        return Unquote(FieldValue(box, "BoxType")) + (instance.Length > 0 ? $" {instance}" : "");
    }

    private static string TitleOf(XElement network) => Unquote(FieldValue(network, "Title")) is { Length: > 0 } title ? $" '{title}'" : "";

    // ---- rules ----------------------------------------------------------------------------------------------

    private static XElement? Data(XElement? root) => root?.Element("XmlArchive")?.Element("Data")?.Element("o");

    private static List<XElement> Networks(XElement? root)
        => Field(Data(root), "NetworkList") is { Name.LocalName: "l2" } list ? list.Elements("o").ToList() : [];

    private sealed class Collector(List<XElement> networks, Func<int, string> scopeOf, int? build)
    {
        /// <summary>The TwinCAT build the body is for; null when unknown.</summary>
        public int? Build { get; } = build;

        public readonly List<GraphicalViolation> Found = [];
        private readonly Dictionary<XElement, string> _hashes = [];
        private readonly Dictionary<XElement, int> _networkIndex = networks.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);

        public int? NetworkOf(XElement e)
        {
            for (var x = e; x is not null; x = x.Parent)
            {
                if (_networkIndex.TryGetValue(x, out var i))
                    return i;
            }
            return null;
        }

        public void Add(string rule, GraphicalRuleAction action, XElement owner, string detail, string message, string? pathSuffix = null)
        {
            var network = NetworkOf(owner);
            // The path starts below the network, so it does not depend on the network's position.
            var stop = network is { } i ? networks[i] : null;
            var where = network is { } n ? $"network {n + 1}{TitleOf(networks[n])}" : "body";
            var element = Describe(owner);
            if (element.Length > 0)
                where += ", " + element;
            if (!_hashes.TryGetValue(owner, out var hash))
                _hashes[owner] = hash = ContentHash(owner);
            Found.Add(new GraphicalViolation(rule, action, where, message)
            {
                Scope = network is { } k ? scopeOf(k) : "body",
                Path = PathOf(owner, stop) +(pathSuffix is null ? "" : "/" + pathSuffix),
                Detail = detail,
                Content = hash,
                Subject = GraphicalViolation.SubjectOf(element),
            });
        }
    }

    private static List<GraphicalViolation> Collect(XElement root, Func<int, string> scopeOf, int? build)
    {
        var data = Data(root);
        var networks = Networks(root);
        var c = new Collector(networks, scopeOf, build);

        if (root.Name.LocalName != "NWL" || data is null || TypeOf(data) != "NWLImplementationObject")
        {
            c.Add("structure", GraphicalRuleAction.Enforce, root, "data", "the body has no XmlArchive/Data/o of type NWLImplementationObject.");
            return c.Found;
        }
        if (root.Element("XmlArchive")?.Element("TypeList") is null)
            c.Add("structure", GraphicalRuleAction.Enforce, root, "typelist", "the body has no XmlArchive/TypeList.");
        if (Field(data, "NetworkList") is not { Name.LocalName: "l2" })
            c.Add("structure", GraphicalRuleAction.Enforce, data, "networklist", "the body has no NetworkList.");

        foreach (var o in data.DescendantsAndSelf("o"))
            CheckObject(o, c);

        CheckIds(data, networks, c);
        CheckDemux(data, networks, c);
        CheckLabels(networks, c);
        CheckTypeList(root, data, FieldClasses, (key, name, message) =>
            c.Add("typelist", GraphicalRuleAction.Enforce, root.Element("XmlArchive")!.Element("TypeList")!, key, message, name));
        return c.Found;
    }

    private static void CheckObject(XElement o, Collector c)
    {
        if (o.Parent is { Name.LocalName: "a" })
            return; // text lines of an ST snippet: not archive objects of this format

        var type = TypeOf(o);
        if (type is null)
        {
            // An untyped list item is reported once, on the list (list typing).
            if (!IsListItem(o))
                c.Add("type", GraphicalRuleAction.Enforce, o, "untyped", "the object has no type (no t, and it is not an item of a list with cet).");
            return;
        }

        foreach (var list in o.Elements("l2"))
        {
            if (ListTypingFault(list) is { } fault)
                c.Add("list-typing", GraphicalRuleAction.Enforce, o, fault.Detail, fault.Message, (string?)list.Attribute("n"));
        }

        if (ExpectedTypes(o) is { } expected && !expected.Contains(type))
        {
            var known = FieldSets.ContainsKey(type);
            c.Add("slot", known ? GraphicalRuleAction.Enforce : GraphicalRuleAction.WarnWhenIntroduced, o, type,
                $"a {type} stands where {string.Join(" or ", expected)} belongs{(known ? "" : " (the type is not known to the validator)")}.");
        }

        if (FieldSets.TryGetValue(type, out var fields))
        {
            var children = o.Elements().ToList();
            if (children.Any(e => e.Attribute("n") is null))
                c.Add("fields", GraphicalRuleAction.Enforce, o, "nameless", $"a {type} has a child element without a field name (n).");
            var names = children.Select(e => (string?)e.Attribute("n")).OfType<string>().ToList();
            var missing = fields.Except(names, StringComparer.Ordinal).ToList();
            var extra = names.Except(fields, StringComparer.Ordinal).ToList();
            var twice = names.GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (missing.Count > 0)
                c.Add("fields", GraphicalRuleAction.Enforce, o, "missing:" + string.Join(",", missing), $"a {type} lacks the field(s) {string.Join(", ", missing)}.");
            if (extra.Count > 0)
                c.Add("fields", GraphicalRuleAction.Enforce, o, "extra:" + string.Join(",", extra), $"a {type} has field(s) it does not have in TwinCAT: {string.Join(", ", extra)}.");
            if (twice.Count > 0)
                c.Add("fields", GraphicalRuleAction.Enforce, o, "twice:" + string.Join(",", twice), $"a {type} has the field(s) {string.Join(", ", twice)} more than once.");
        }

        foreach (var v in o.Elements("v"))
        {
            if ((string?)v.Attribute("n") is not { } n || !FieldClasses.TryGetValue(n, out var kind))
                continue;
            var value = ValueOf(v);
            if (!HasForm(kind, value))
                c.Add("lexical", GraphicalRuleAction.Enforce, o, n, $"{n} is '{Shorten(value)}'; it must be {FormName(kind)}.");
        }

        switch (type)
        {
            case "BoxTreeBox":
                CheckBox(o, c);
                break;
            case "Operand" when o.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "OutputItems":
                // The editor writes LValue=true on outputs. The PLCopen import writes false, and such a body compiles
                // (docs/GRAPHICAL_PROBES.md, section 6). So this is only a note when an edit introduces it.
                if (FieldValue(o, "LValue") != "true" && Unquote(FieldValue(o, "Operand")).Trim().Length > 0)
                    c.Add("lvalue", GraphicalRuleAction.WarnWhenIntroduced, o, "",
                        $"the output operand {Unquote(FieldValue(o, "Operand"))} has LValue={FieldValue(o, "LValue") ?? "null"}; the editor writes true. TwinCAT compiles it either way.");
                break;
            case "Flags":
                if (int.TryParse(FieldValue(o, "Flags"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var flags))
                    CheckFlagBits(o, flags, c);
                break;
        }
    }

    /// <summary>
    /// The Flags bits as measured on XAE (<see cref="NwlFlags"/>): bits 4 (jump) and 8 (return) act only on a coil,
    /// and TwinCAT ignores them elsewhere, like bit 64 everywhere. Any other bit is unknown.
    /// </summary>
    private static void CheckFlagBits(XElement flagsObject, int flags, Collector c)
    {
        var text = flags.ToString(CultureInfo.InvariantCulture);
        if ((flags & ~NwlFlags.KnownBits) != 0)
            c.Add("flag-bits", GraphicalRuleAction.Warn, flagsObject, text,
                $"Flags {flags} has bits whose meaning is not known (known: 1 negated, 2 set, 3 reset, 4 jump and 8 return on a coil, 16 rising and 32 falling edge).");
        var coil = IsCoilFlags(flagsObject);
        var ignored = (flags & NwlFlags.IgnoredBit) | (coil ? 0 : flags & (NwlFlags.Jump | NwlFlags.Return));
        if (ignored != 0)
            c.Add("flag-bits", GraphicalRuleAction.WarnWhenIntroduced, flagsObject, "ignored " + text,
                $"Flags {flags}: TwinCAT ignores bit(s) {ignored} here{(coil ? "" : "; jump (4) and return (8) act only on a coil")}.");
        if (coil && (flags & (NwlFlags.Jump | NwlFlags.Return)) == (NwlFlags.Jump | NwlFlags.Return))
            c.Add("flag-bits", GraphicalRuleAction.Warn, flagsObject, "jump-return " + text,
                $"Flags {flags} makes the coil a jump (4) and a return (8) at once; use one of the two.");
    }

    /// <summary>The Flags object of a coil: an operand in the OutputItems of an assignment node.</summary>
    private static bool IsCoilFlags(XElement flagsObject)
        => (string?)flagsObject.Attribute("n") == "Flags" && flagsObject.Parent is { } operand && IsCoil(operand);

    internal static bool IsCoil(XElement operand)
        => TypeOf(operand) == "Operand" && operand.Parent is { Name.LocalName: "l2" } list && (string?)list.Attribute("n") == "OutputItems" &&
           list.Parent is { } outputList && TypeOf(outputList) == "OutputItemList" && outputList.Parent is { } owner && TypeOf(owner) == "BoxTreeAssign";

    /// <summary>The types an object may have where it stands, or null where the validator has no rule.</summary>
    private static string[]? ExpectedTypes(XElement o)
    {
        if (o.Parent is { Name.LocalName: "l2" } list)
        {
            return (string?)list.Attribute("n") switch
            {
                "NetworkList" => ["Network"],
                "NetworkItems" or "InputItems" or "Trees" => TreeNodes,
                "OutputItems" => ["Operand"],
                "InputFlags" => ["Flags"],
                "ILLines" => ["ILStatement"],
                _ => null,
            };
        }
        var parentType = o.Parent is { Name.LocalName: "o" } parent ? TypeOf(parent) : null;
        return ((string?)o.Attribute("n"), parentType) switch
        {
            ("RValue" or "Input", _) => TreeNodes,
            ("Instance", _) => ["Operand"],
            ("Flags", _) => ["Flags"],
            ("InputParam" or "OutputParam", _) => ["ParamList"],
            ("OutputItems", _) => ["OutputItemList"],
            ("Operand", "BoxTreeOperand" or "ILStatement") => ["Operand"],
            ("STSnippet", "BoxTreeBox") => ["STSnippet"],
            ("STSnippet", "STSnippet") => ["STImplementationObject"],
            ("TextDocument", _) => ["TextDocument"],
            _ => null,
        };
    }

    private static void CheckBox(XElement box, Collector c)
    {
        var callType = FieldValue(box, "CallType") ?? "";
        var boxType = Unquote(FieldValue(box, "BoxType"));
        var inputs = Field(box, "InputItems") is { Name.LocalName: "l2" } inputList ? inputList.Elements().ToList() : [];
        var outputs = Field(Field(box, "OutputItems"), "OutputItems") is { Name.LocalName: "l2" } outputList ? outputList.Elements().ToList() : [];

        if (inputs.Any(e => e.Name.LocalName == "n"))
            c.Add("input-null", GraphicalRuleAction.Enforce, box, "", "InputItems has a null entry; an input is an operand, a box or an open-pin terminator, never null.");
        if (outputs.Count(e => e.Name.LocalName == "n") > 1)
            c.Add("output-null", GraphicalRuleAction.Enforce, box, "", "OutputItems has more than one null (continuing) entry; a box has at most one output that continues the network.");

        List<XElement>? NameList(string param, string list) => Field(Field(box, param), list) is { Name.LocalName: "l2" } l ? l.Elements().ToList() : null;
        foreach (var param in new[] { "InputParam", "OutputParam" })
        {
            if (NameList(param, "Names") is { } names && NameList(param, "Types") is { } types && names.Count != types.Count)
                c.Add("paramlist", GraphicalRuleAction.Enforce, box, param, $"{param} has {names.Count} name(s) but {types.Count} type(s); the two lists are parallel.");
        }

        var outputNames = NameList("OutputParam", "Names");
        if (outputNames is not null && outputNames.Count != outputs.Count &&
            !(callType is "Action" or "Program" && outputNames.Count == 0 && outputs.Count == 1))
            c.Add("output-names", GraphicalRuleAction.Enforce, box, $"{outputNames.Count}/{outputs.Count}",
                $"OutputParam has {outputNames.Count} name(s) but OutputItems has {outputs.Count} entr{(outputs.Count == 1 ? "y" : "ies")}; outputs would be wired to the wrong pins.");

        // An output operand with a null name (<n n="Operand" />). 3.1.4024 leaves the POU out of the compile and the
        // export; 3.1.4026 builds it. An empty name ("") builds on both and is what the editor writes
        // (docs/GRAPHICAL_PROBES.md, section 14). The owner is the operand, so a stored one stays an existing violation
        // while the box around it changes.
        for (var k = 0; k < outputs.Count; k++)
        {
            if (outputs[k] is not { Name.LocalName: "o" } output || Field(output, "Operand") is not { Name.LocalName: "n" })
                continue;
            var pin = outputNames is not null && k < outputNames.Count && ValueOf(outputNames[k]).Trim() is { Length: > 0 } pinName ? $" ({pinName})" : "";
            var where = $"output {k + 1}{pin} of box {BoxName(box)} has a null name (<n n=\"Operand\" />)";
            if (TwinCatBuilds.Is4026OrLater(c.Build))
                c.Add("output-unnamed", GraphicalRuleAction.WarnWhenIntroduced, output, k.ToString(CultureInfo.InvariantCulture),
                    $"{where}. TwinCAT {TwinCatBuilds.Describe(c.Build)} builds it, but 3.1.4024 leaves the POU out of the compile and the export. " +
                    "XAE's editor writes an empty name, <v n=\"Operand\">\"\"</v>.");
            else
                c.Add("output-unnamed", GraphicalRuleAction.Enforce, output, k.ToString(CultureInfo.InvariantCulture),
                    $"{where}. On TwinCAT 3.1.4024 this leaves the POU out of the compile and the export (measured)" +
                    (c.Build is null ? "; the TwinCAT build is not known, so the 3.1.4024 rule applies" : "") +
                    ". Write an empty name instead, <v n=\"Operand\">\"\"</v>, as XAE's editor does");
        }

        if (FieldValue(box, "EN") == "true" && (NameList("InputParam", "Names") is not { Count: > 0 } inNames || ValueOf(inNames[0]).Trim() != "EN"))
            c.Add("en", GraphicalRuleAction.Enforce, box, "EN", "EN=true, but the first input name is not EN.");
        if (FieldValue(box, "ENO") == "true" && (outputNames is not { Count: > 0 } || ValueOf(outputNames[0]).Trim() != "ENO"))
            c.Add("en", GraphicalRuleAction.Enforce, box, "ENO", "ENO=true, but the first output name is not ENO.");

        var instance = Field(box, "Instance");
        var named = Unquote(FieldValue(instance, "Operand")).Trim().Length > 0;
        var isInstance = FieldValue(instance, "IsInstance") == "true";
        if (callType == "FunctionBlock" && !(named && isInstance))
            c.Add("fb-instance", GraphicalRuleAction.Enforce, box, "fb", "a function block call needs a named Instance with IsInstance=true.");
        else if (callType is not ("FunctionBlock" or "Method") && named)
            c.Add("fb-instance", GraphicalRuleAction.Enforce, box, "not-fb", $"CallType {callType} has a named Instance; only a function block (or method) call has one.");

        var provides = FieldValue(box, "ProvidesSTSnippet") == "true";
        var hasSnippet = Field(box, "STSnippet") is { Name.LocalName: "o" };
        if (provides != hasSnippet)
            c.Add("st-snippet", GraphicalRuleAction.Enforce, box, "", $"ProvidesSTSnippet={(provides ? "true" : "false")}, but the box {(hasSnippet ? "has" : "has no")} STSnippet.");

        if (Field(box, "InputFlags") is { Name.LocalName: "l2" } flagList)
        {
            var flags = flagList.Elements().ToList();
            if (flags.Count < inputs.Count)
                c.Add("input-flags", GraphicalRuleAction.Enforce, box, $"{flags.Count}<{inputs.Count}",
                    $"{inputs.Count} input(s) in InputItems but only {flags.Count} entr{(flags.Count == 1 ? "y" : "ies")} in InputFlags; the negation flags no longer line up with the inputs.");
            for (var i = 0; i < Math.Min(flags.Count, inputs.Count); i++)
            {
                // The low two bits are one field: 1 negated, 2 set, 3 reset.
                var slot = FlagsValue(flags[i]);
                var own = OwnFlags(inputs[i]);
                if ((slot & NwlFlags.ModifierMask) == 0 || (own & NwlFlags.ModifierMask) == 0)
                    continue;
                if (slot == NwlFlags.Negated && own == NwlFlags.Negated)
                    c.Add("double-negation", GraphicalRuleAction.Enforce, box, i.ToString(CultureInfo.InvariantCulture),
                        $"input {i + 1} is negated twice: in InputFlags and in the input's own Flags. Use one of the two.");
                else
                    c.Add("negation-both", GraphicalRuleAction.Warn, box, i.ToString(CultureInfo.InvariantCulture),
                        $"input {i + 1} has a negation, set or reset both in InputFlags ({slot}) and in its own Flags ({own}).");
            }
        }

        if (!CallTypes.Contains(callType) && !OperatorBoxTypes.ContainsKey(callType))
            c.Add("call-type", GraphicalRuleAction.Warn, box, callType, $"CallType {callType} is not known to the validator.");
        else if (OperatorBoxTypes.TryGetValue(callType, out var expected) && !string.Equals(expected, boxType, StringComparison.OrdinalIgnoreCase))
            c.Add("call-type", GraphicalRuleAction.Warn, box, callType, $"CallType {callType} goes with box type {expected}, not {boxType}.");
        else if (callType == "Conversion" && !boxType.Contains("TO_", StringComparison.OrdinalIgnoreCase))
            c.Add("call-type", GraphicalRuleAction.Warn, box, callType, $"CallType Conversion with box type {boxType}, which is not a conversion.");

        if (callType == "FunctionBlock" && Unquote(FieldValue(instance, "Type")).Trim() is { Length: > 0 } instanceType &&
            !SameTypeName(instanceType, boxType))
            c.Add("instance-type", GraphicalRuleAction.Warn, box, "", $"the instance has type {instanceType}, the box shows {boxType}.");
    }

    private static bool SameTypeName(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
           a.EndsWith("." + b, StringComparison.OrdinalIgnoreCase) || b.EndsWith("." + a, StringComparison.OrdinalIgnoreCase);

    private static int FlagsValue(XElement? flagsObject)
        => int.TryParse(FieldValue(flagsObject, "Flags"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var f) ? f : 0;

    private static int OwnFlags(XElement input) => TypeOf(input) switch
    {
        "BoxTreeOperand" => FlagsValue(Field(Field(input, "Operand"), "Flags")),
        "BoxTreeBox" or "BoxTreeAssign" or "BoxTreeTerminator" => FlagsValue(Field(input, "Flags")),
        _ => 0,
    };

    private static void CheckIds(XElement data, List<XElement> networks, Collector c)
    {
        var first = new Dictionary<long, XElement>();
        foreach (var (id, value, isNetwork) in IdValues(data))
        {
            if (isNetwork)
                continue;
            if (first.TryGetValue(id, out var earlier))
                c.Add("duplicate-id", GraphicalRuleAction.Enforce, value.Parent!, id.ToString(CultureInfo.InvariantCulture),
                    $"Id {id}L is also used by {(c.NetworkOf(earlier) is { } n ? $"network {n + 1}" : "the body")} ({Describe(earlier.Parent!)}); element Ids are unique in the body.");
            else
                first[id] = value;
        }

        var networkIds = new Dictionary<long, int>();
        for (var i = 0; i < networks.Count; i++)
        {
            if (IdOf(networks[i]) is not { } id || id < 1 || id > MaxCheckedId)
                continue;
            if (networkIds.TryGetValue(id, out var other))
                c.Add("duplicate-id", GraphicalRuleAction.Enforce, networks[i], "network " + id.ToString(CultureInfo.InvariantCulture),
                    $"network Id {id}L is also the Id of network {other + 1}.");
            else
                networkIds[id] = i;
        }
    }

    private static void CheckDemux(XElement data, List<XElement> networks, Collector c)
    {
        var definedIn = new Dictionary<int, int?>();
        foreach (var demux in Demuxes(data))
        {
            if (!demux.Definition || demux.VarId is not { } x)
                continue;
            var network = c.NetworkOf(demux.Element);
            if (definedIn.TryGetValue(x, out var other))
                c.Add("demux", GraphicalRuleAction.Enforce, demux.Element, "twice",
                    $"VarId {x} is defined a second time (first in {(other is { } n ? $"network {n + 1}" : "the body")}); each shared rung condition has its own VarId.");
            else
                definedIn[x] = network;
            if (demux.Element.Parent is not { Name.LocalName: "l2" } list || (string?)list.Attribute("n") != "NetworkItems" ||
                network is not { } k || list.Parent != networks[k])
                c.Add("demux", GraphicalRuleAction.Enforce, demux.Element, "nested", $"the definition of VarId {x} is not a direct item of its network.");
        }

        foreach (var network in networks)
        {
            var defined = new HashSet<int>();
            foreach (var demux in Demuxes(network))
            {
                if (demux.VarId is not { } x)
                {
                    c.Add("demux", GraphicalRuleAction.Enforce, demux.Element, "varid", "a demux has no VarId.");
                    continue;
                }
                if (demux.Definition)
                    defined.Add(x);
                else if (!defined.Contains(x))
                    c.Add("demux", GraphicalRuleAction.Enforce, demux.Element, "reference " + x.ToString(CultureInfo.InvariantCulture),
                        $"a reference to VarId {x} has no definition earlier in the same network.");
            }
        }

        if (Field(data, "BranchCounter") is { Name.LocalName: "v" } counterField &&
            int.TryParse(ValueOf(counterField), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var counter) &&
            Demuxes(data).Select(d => d.VarId ?? 0).DefaultIfEmpty(0).Max() is var max && max > counter)
            c.Add("branch-counter", GraphicalRuleAction.Warn, data, "", $"BranchCounter is {counter}, below the highest VarId {max}.");
    }

    private static void CheckLabels(List<XElement> networks, Collector c)
    {
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < networks.Count; i++)
        {
            var label = Unquote(FieldValue(networks[i], "Label")).Trim();
            if (label.Length == 0)
                continue;
            // A duplicate label fails the build (C0116) on 3.1.4024 and 3.1.4026. Projects that build hold label
            // texts that are not identifiers ("//text with spaces") twice, so only an identifier is enforced.
            if (seen.TryGetValue(label, out var other))
            {
                var identifier = System.Text.RegularExpressions.Regex.IsMatch(label, "^[A-Za-z_][A-Za-z0-9_]*$");
                c.Add("label", identifier ? GraphicalRuleAction.Enforce : GraphicalRuleAction.Warn, networks[i], label,
                    identifier
                        ? $"label '{label}' is also the label of network {other + 1}; TwinCAT does not build a duplicate label (C0116)."
                        : $"label '{label}' is also the label of network {other + 1}. It is not an identifier, so no jump can use it.");
            }
            else
            {
                seen[label] = i;
            }
        }

        // A jump is a coil with flag 4 whose operand names the label. A jump to a label that does not exist fails the
        // build (C0117). A coil with 4 and 8 together is reported by the flag rule.
        foreach (var network in networks)
        {
            if (FieldValue(network, "OutCommented") == "true")
                continue;
            foreach (var operand in network.Descendants("o").Where(IsCoil))
            {
                var flags = FlagsValue(Field(operand, "Flags"));
                if ((flags & (NwlFlags.Jump | NwlFlags.Return)) != NwlFlags.Jump)
                    continue;
                var target = Unquote(FieldValue(operand, "Operand")).Trim();
                if (!seen.ContainsKey(target))
                    c.Add("jump-target", GraphicalRuleAction.Enforce, operand, target,
                        target.Length == 0
                            ? "the jump (coil flag 4) names no label; TwinCAT does not build it (C0117)."
                            : $"the jump (coil flag 4) goes to label '{target}', which no network has; TwinCAT does not build it (C0117).");
            }
        }
    }

    private static string Describe(XElement o)
    {
        var type = TypeOf(o);
        var id = FieldValue(o, "Id") is { Length: > 0 } v ? $" id {v}" : "";
        return type switch
        {
            "Network" => "",
            "NWLImplementationObject" => "",
            "BoxTreeBox" => $"box {BoxName(o)}{id}",
            "BoxTreeOperand" => $"operand {Unquote(FieldValue(Field(o, "Operand"), "Operand"))}{id}",
            "BoxTreeAssign" => $"assignment to {Unquote(FieldValue(Field(Field(o, "OutputItems"), "OutputItems")?.Elements("o").FirstOrDefault(), "Operand"))}{id}",
            "Operand" => Unquote(FieldValue(o, "Operand")) is { Length: > 0 } name ? $"operand {name}{id}" : $"operand with no name{id}",
            "BoxTreeDemux" => $"demux VarId {FieldValue(o, "VarId")}{id}",
            null => o.Name.LocalName == "TypeList" ? "TypeList" : $"<{o.Name.LocalName}>",
            _ => type + id,
        };
    }

    private static string Shorten(string value) => value.Length > 40 ? value[..40] + "..." : value;
}
