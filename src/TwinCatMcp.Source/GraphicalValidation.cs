using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>What a validator does with a rule that a body breaks.</summary>
public enum GraphicalRuleAction
{
    /// <summary>A write that introduces it is refused.</summary>
    Enforce,

    /// <summary>Reported; never refused.</summary>
    Warn,

    /// <summary>Reported only when the write introduces it; one the stored body already has is not mentioned.</summary>
    WarnWhenIntroduced,
}

/// <summary>
/// One broken rule in a graphical body. <see cref="Where"/> names the network and element for people; the
/// differential comparison uses the rule, the network the element belongs to (by its position in the body before
/// the edit), the element's structural path inside that network and a rule detail, and as a second chance the
/// content of the element. An Id alone is never the key.
/// </summary>
public sealed record GraphicalViolation(string Rule, GraphicalRuleAction Action, string Where, string Message)
{
    /// <summary>The network the element belongs to, as a position in the body before the edit ("n3"), "new2" for an inserted network, "body" otherwise.</summary>
    internal string Scope { get; init; } = "body";

    /// <summary>Structural path from the network (or the archive's data object) to the element, with field names and list positions.</summary>
    internal string Path { get; init; } = "";

    /// <summary>What exactly is wrong (a count, a field name), so a different fault on the same element is a different violation.</summary>
    internal string Detail { get; init; } = "";

    /// <summary>Hash of the canonical text of the element the violation belongs to.</summary>
    internal string Content { get; init; } = "";

    /// <summary>The kind and name of the element (for example "operand bQ1"), without its Id.</summary>
    internal string Subject { get; init; } = "";

    /// <summary>The element description without a trailing " id 12L".</summary>
    internal static string SubjectOf(string description) => System.Text.RegularExpressions.Regex.Replace(description, @" id -?\d+L$", "");

    public string Text => $"{Where}: {Message}";

    public override string ToString() => Text;
}

/// <summary>The outcome of checking an edit of a graphical body: what is refused, what is reported, what the server repaired.</summary>
/// <param name="Body">The body to write: the new body with the repairs applied (the same string when nothing was repaired).</param>
/// <param name="Refused">Enforced rules the edit breaks and the stored body did not break.</param>
/// <param name="Warnings">Warn rules the edit breaks newly.</param>
/// <param name="Existing">Rules the stored body already broke and still breaks: reported, never refused.</param>
/// <param name="Repairs">What the server changed in the inserted or changed parts, one line each.</param>
/// <param name="Removal">What the edit removes, and whether that blocks it.</param>
public sealed record GraphicalCheckResult(
    string Body,
    IReadOnlyList<GraphicalViolation> Refused,
    IReadOnlyList<GraphicalViolation> Warnings,
    IReadOnlyList<GraphicalViolation> Existing,
    IReadOnlyList<string> Repairs,
    GraphicalRemovalReport Removal);

/// <summary>
/// The edit a network operation makes, so the old and new networks are matched by the operation instead of by
/// content: replace and delete name an old network, insert names the position the new one gets.
/// </summary>
/// <param name="Operation">replace, insert or delete.</param>
/// <param name="Network">1-based: the old network for replace and delete, the new network for insert.</param>
public sealed record GraphicalEditScope(string Operation, int Network);

/// <summary>Helpers shared by the NWL and CFC validators.</summary>
internal static class GraphicalRules
{
    // Lexical classes: b = boolean, i = Int32, l = Int64 Id ("12L"), s = quoted string, w = word (an enum value with t).
    private static readonly Regex Bool = new("^(true|false)$", RegexOptions.CultureInvariant);
    private static readonly Regex Int = new(@"^-?\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Long = new(@"^-?\d+L$", RegexOptions.CultureInvariant);
    private static readonly Regex Word = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    public static bool HasForm(char kind, string value) => kind switch
    {
        'b' => Bool.IsMatch(value),
        'i' => Int.IsMatch(value),
        'l' => Long.IsMatch(value),
        's' => value.Length >= 2 && value[0] == '"' && value[^1] == '"',
        'w' => Word.IsMatch(value),
        _ => true,
    };

    public static string FormName(char kind) => kind switch
    {
        'b' => "true or false",
        'i' => "an integer",
        'l' => "an integer with an L suffix (12L)",
        's' => "a string in double quotes",
        'w' => "a single word",
        _ => "?",
    };

    /// <summary>The primitive type a value of this lexical class is stored as.</summary>
    public static string? PrimitiveOf(char kind) => kind switch
    {
        'b' => "Boolean",
        'i' => "Int32",
        'l' => "Int64",
        's' => "String",
        _ => null,
    };

    /// <summary>The lexical class of a value that is not in the field table.</summary>
    public static char ClassOf(string value)
        => Bool.IsMatch(value) ? 'b' : Long.IsMatch(value) ? 'l' : Int.IsMatch(value) ? 'i' : HasForm('s', value) ? 's' : 'w';

    public static string ValueOf(XElement element) => string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));

    public static XElement? Field(XElement? o, string name) => o?.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == name);

    public static string? FieldValue(XElement? o, string name) => Field(o, name) is { Name.LocalName: "v" } v ? ValueOf(v) : null;

    public static string Unquote(string? value)
        => value is { Length: >= 2 } && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value ?? "";

    /// <summary>The type of an archive object: its own t, or the cet of the list it is an item of.</summary>
    public static string? TypeOf(XElement o)
        => (string?)o.Attribute("t") ?? (o.Parent is { Name.LocalName: "l2" } list ? (string?)list.Attribute("cet") : null);

    public static bool IsListItem(XElement e) => e.Parent is { Name.LocalName: "l2" };

    /// <summary>Path from <paramref name="stop"/> (exclusive) to <paramref name="element"/>: field names, list positions.</summary>
    public static string PathOf(XElement element, XElement? stop)
    {
        var steps = new List<string>();
        for (var e = element; e is not null && e != stop; e = e.Parent)
        {
            if (e.Parent is { Name.LocalName: "l2" } list)
                steps.Add($"{(string?)list.Attribute("n") ?? "l2"}[{list.Elements().TakeWhile(x => x != e).Count()}]");
            else if ((string?)e.Attribute("n") is { } n && e.Name.LocalName != "l2")
                steps.Add(n);
        }
        steps.Reverse();
        return string.Join("/", steps);
    }

    public static string ContentHash(XElement element) => PlcCodeComparison.Sha256(GraphicalBody.Canonical(element));

    /// <summary>A hash that also sees what the canonical form folds (list typing, field order), but not layout whitespace.</summary>
    public static string StrictHash(XElement element)
    {
        var copy = new XElement(element);
        GraphicalXml.StripLayout(copy);
        return PlcCodeComparison.Sha256(GraphicalXml.Serialize(copy, canonical: true));
    }

    /// <summary>
    /// The violations of <paramref name="after"/> that <paramref name="before"/> does not have already. A violation is
    /// "already there" when the old body has one with the same rule, network, path, detail and element kind and name
    /// (so a rewritten element at the same place does not inherit the old fault); if not, when the old body
    /// has one with the same rule, network, detail and element content (the element moved inside its network). Each
    /// old violation matches at most one new one, so a second copy of a fault is new.
    /// </summary>
    public static (List<GraphicalViolation> Introduced, List<GraphicalViolation> Existing) Classify(
        IReadOnlyList<GraphicalViolation> before, IReadOnlyList<GraphicalViolation> after)
    {
        var used = new bool[before.Count];
        var exact = Index(v => $"{v.Rule}|{v.Scope}|{v.Path}|{v.Detail}|{v.Subject}");
        var moved = Index(v => $"{v.Rule}|{v.Scope}|{v.Content}|{v.Detail}");
        var matched = new bool[after.Count];

        for (var i = 0; i < after.Count; i++)
            matched[i] = Take(exact, $"{after[i].Rule}|{after[i].Scope}|{after[i].Path}|{after[i].Detail}|{after[i].Subject}");
        for (var i = 0; i < after.Count; i++)
        {
            if (!matched[i] && after[i].Content.Length > 0)
                matched[i] = Take(moved, $"{after[i].Rule}|{after[i].Scope}|{after[i].Content}|{after[i].Detail}");
        }

        var introduced = new List<GraphicalViolation>();
        var existing = new List<GraphicalViolation>();
        for (var i = 0; i < after.Count; i++)
            (matched[i] ? existing : introduced).Add(after[i]);
        return (introduced, existing);

        Dictionary<string, Queue<int>> Index(Func<GraphicalViolation, string> key)
        {
            var index = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (var i = 0; i < before.Count; i++)
            {
                if (!index.TryGetValue(key(before[i]), out var queue))
                    index[key(before[i])] = queue = new Queue<int>();
                queue.Enqueue(i);
            }
            return index;
        }

        bool Take(Dictionary<string, Queue<int>> index, string key)
        {
            if (!index.TryGetValue(key, out var queue))
                return false;
            while (queue.Count > 0)
            {
                var i = queue.Dequeue();
                if (used[i])
                    continue;
                used[i] = true;
                return true;
            }
            return false;
        }
    }

    /// <summary>Puts the result of a validation together: refused, new warnings and existing ones.</summary>
    public static GraphicalCheckResult Result(string body, IReadOnlyList<GraphicalViolation> before, IReadOnlyList<GraphicalViolation> after,
        IReadOnlyList<string> repairs, GraphicalRemovalReport removal)
    {
        var (introduced, existing) = Classify(before, after);
        return new GraphicalCheckResult(body,
            introduced.Where(v => v.Action == GraphicalRuleAction.Enforce).ToList(),
            introduced.Where(v => v.Action != GraphicalRuleAction.Enforce).ToList(),
            existing.Where(v => v.Action != GraphicalRuleAction.WarnWhenIntroduced).ToList(),
            repairs, removal);
    }

    // ---- TypeList ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The TypeList a body needs: every type named by a t or cet, and the primitive type of every named value without
    /// a t (Boolean, Int32, Int64, String), by the field's lexical class (<paramref name="fieldClasses"/>) or, for a
    /// field not in the table, by the value's form.
    /// </summary>
    public static SortedSet<string> RequiredTypes(XElement data, IReadOnlyDictionary<string, char> fieldClasses)
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var element in data.DescendantsAndSelf())
        {
            if ((string?)element.Attribute("t") is { Length: > 0 } t)
                types.Add(t);
            if ((string?)element.Attribute("cet") is { Length: > 0 } cet)
                types.Add(cet);
            if (element.Name.LocalName == "v" && element.Attribute("t") is null && (string?)element.Attribute("n") is { } n)
            {
                var kind = fieldClasses.TryGetValue(n, out var known) ? known : ClassOf(ValueOf(element));
                if (PrimitiveOf(kind) is { } primitive)
                    types.Add(primitive);
            }
        }
        return types;
    }

    /// <summary>Violations of the TypeList rule: one entry per used type, none other, the catalog's GUID, no duplicate.</summary>
    public static void CheckTypeList(XElement root, XElement data, IReadOnlyDictionary<string, char> fieldClasses, Action<string, string, string> add)
    {
        var typeList = root.Element("XmlArchive")?.Element("TypeList");
        if (typeList is null)
            return; // reported by the structure rule
        var required = RequiredTypes(data, fieldClasses);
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

    /// <summary>
    /// Repairs the TypeList faults whose keys are in <paramref name="keys"/> (the ones the edit introduced): adds a
    /// missing type with the catalog GUID, removes an unused one, corrects a GUID. Returns one line per change.
    /// </summary>
    public static List<string> RepairTypeList(XElement root, IEnumerable<string> keys)
    {
        var repairs = new List<string>();
        var typeList = root.Element("XmlArchive")?.Element("TypeList");
        if (typeList is null)
            return repairs;
        foreach (var key in keys.Distinct())
        {
            var parts = key.Split('|');
            var name = parts[1];
            switch (parts[0])
            {
                case "missing" when ArchiveTypeCatalog.TryGetGuid(name, out var guid):
                    var last = typeList.Elements("Type").LastOrDefault();
                    var entry = new XElement("Type", new XAttribute("n", name), guid);
                    if (last is null)
                    {
                        typeList.Add(entry);
                    }
                    else
                    {
                        var layout = last.PreviousNode as XText;
                        last.AddAfterSelf(entry);
                        if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                            last.AddAfterSelf(new XText(layout.Value));
                    }
                    repairs.Add($"TypeList: added type '{name}' with GUID {guid}.");
                    break;
                case "extra":
                    foreach (var unused in typeList.Elements("Type").Where(t => (string?)t.Attribute("n") == name).ToList())
                    {
                        if (unused.PreviousNode is XText space && string.IsNullOrWhiteSpace(space.Value))
                            space.Remove();
                        unused.Remove();
                    }
                    repairs.Add($"TypeList: removed type '{name}', which the body no longer uses.");
                    break;
                case "guid" when ArchiveTypeCatalog.TryGetGuid(name, out var right):
                    foreach (var wrong in typeList.Elements("Type").Where(t => (string?)t.Attribute("n") == name))
                        wrong.Value = right;
                    repairs.Add($"TypeList: GUID of type '{name}' set to {right}.");
                    break;
            }
        }
        return repairs;
    }

    /// <summary>
    /// Re-derives the list typing of every list under <paramref name="part"/> the way TwinCAT writes it: a list whose
    /// object items all have one type carries that type as cet and the items carry no t; a list with items of several
    /// types has a t on every item and no cet; an empty list has no cet; a Names or Types list of values has cet
    /// "String". Items whose type cannot be told are left alone. Returns how many lists changed.
    /// </summary>
    public static int RepairListTyping(XElement part)
    {
        var changed = 0;
        foreach (var list in part.DescendantsAndSelf("l2").ToList())
        {
            var objects = list.Elements("o").ToList();
            var values = list.Elements("v").ToList();
            var cet = (string?)list.Attribute("cet");
            if (objects.Count == 0)
            {
                var name = (string?)list.Attribute("n");
                var wanted = values.Count > 0 && name is "Names" or "Types" ? "String" : values.Count > 0 ? cet : null;
                if (!string.Equals(cet, wanted, StringComparison.Ordinal))
                {
                    list.SetAttributeValue("cet", wanted);
                    changed++;
                }
                continue;
            }

            var types = objects.Select(o => (string?)o.Attribute("t") ?? cet).ToList();
            if (types.Any(t => t is null))
                continue;
            var distinct = types.Distinct(StringComparer.Ordinal).ToList();
            var before = Signature();
            if (distinct.Count == 1)
            {
                list.SetAttributeValue("cet", distinct[0]);
                foreach (var o in objects)
                    o.Attribute("t")?.Remove();
            }
            else
            {
                list.Attribute("cet")?.Remove();
                for (var i = 0; i < objects.Count; i++)
                    objects[i].SetAttributeValue("t", types[i]);
            }
            if (Signature() != before)
                changed++;

            string Signature() => (string?)list.Attribute("cet") + "|" + string.Join(",", objects.Select(o => (string?)o.Attribute("t")));
        }
        return changed;
    }

    /// <summary>The list typing rule: cet on the list or t on every object item, never both; an empty list has no cet.</summary>
    public static (string Detail, string Message)? ListTypingFault(XElement list)
    {
        var cet = (string?)list.Attribute("cet");
        var objects = list.Elements("o").ToList();
        var name = (string?)list.Attribute("n");
        if (cet is not null && !list.Elements().Any())
            return ("empty-cet", $"the empty list {name} has cet=\"{cet}\"; an empty list has none.");
        if (cet is not null && objects.Any(o => o.Attribute("t") is not null))
            return ("both", $"the list {name} has cet=\"{cet}\" and items with their own t; use one of the two.");
        if (cet is null && objects.Any(o => o.Attribute("t") is null))
            return ("untyped", $"the list {name} has items without a type: give the list a cet or each item a t.");
        return null;
    }

    public static bool TryParseId(string value, out long id)
    {
        id = 0;
        return value.Length > 1 && value[^1] == 'L' && long.TryParse(value.AsSpan(0, value.Length - 1), System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out id);
    }
}
