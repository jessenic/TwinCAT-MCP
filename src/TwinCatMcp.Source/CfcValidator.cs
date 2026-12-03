using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// Checks CFC bodies before they are written (hardening plan, section 4.3): one Id space, connections between
/// existing pins, at most one connection per input, box texts that line up with the pins, the TypeList, the form of
/// Bounds. Like <see cref="NwlValidator"/> the check is differential: a body TwinCAT wrote with dangling connections,
/// a sentinel Id or overlapping elements can still be edited, and only what the edit introduces is refused.
/// The edit operations are in <see cref="CfcEditor"/>; the only repair here is the TypeList.
///
/// Which rule refuses and which only warns follows XAE's reaction table (docs/GRAPHICAL_PROBES.md, section 11):
/// refused is what XAE does not store, leaves unbound, or turns into other logic (a box with too few texts, a type
/// the catalog lacks, two pins with one Id, a composer or selector whose texts do not name the structure); a warning
/// is what XAE stores, builds and exports unchanged (non-zero bounds of pins and texts, an extra box text, an Id shared
/// by an element and a text, overlapping elements).
/// </summary>
public static class CfcValidator
{
    internal static readonly Dictionary<string, char> FieldClasses = new(StringComparer.Ordinal)
    {
        ["AutoSizeCanvas"] = 'b', ["ContainsExtensibleInputs"] = 'b', ["EnEno"] = 'b', ["Forced"] = 'b', ["IsExtensiblePin"] = 'b',
        ["Modifiable"] = 'b', ["Negated"] = 'b', ["PretendsToBeConnected"] = 'b',
        ["CanvasHeight"] = 'i', ["CanvasWidth"] = 'i', ["PageArea"] = 'i',
        ["DestPinId"] = 'l', ["Id"] = 'l', ["OwningPageId"] = 'l', ["SourcePinId"] = 'l',
        ["Bounds"] = 's', ["ProcessValue"] = 's', ["Text"] = 's',
        ["Access"] = 'w', ["KindOfCall"] = 'w', ["SetReset"] = 'w', ["SetResetRef"] = 'w',
    };

    // An in-out pin (VAR_IN_OUT) takes a connection and passes the variable on, so it counts on both sides.
    private static readonly HashSet<string> InputPins = new(StringComparer.Ordinal) { "CFCInputPin", "CFCInputPinWithSetReset", "CFCInOutPin" };
    private static readonly HashSet<string> OutputPins = new(StringComparer.Ordinal) { "CFCOutputPin", "CFCInOutPin" };

    /// <summary>Objects TwinCAT stores with zero bounds: the position comes from the element they belong to.</summary>
    private static readonly HashSet<string> ZeroBounds = new(StringComparer.Ordinal)
    {
        "CFCInputPin", "CFCInputPinWithSetReset", "CFCOutputPin", "CFCText", "CFCReturnText", "CFCConnection",
    };

    private static readonly Regex BoundsForm = new(@"^""(-?\d+), (-?\d+), (-?\d+), (-?\d+)""$", RegexOptions.CultureInvariant);
    private const string NoBounds = "\"0, 0, 0, 0\"";

    /// <summary>
    /// Every rule a body breaks that has no stored version (a new object, an import). <paramref name="declaration"/>
    /// (the POU's declaration) enables the instance check. A connection to an Id that no object has is a warning here:
    /// TwinCAT itself stores such dangling connections.
    /// </summary>
    public static IReadOnlyList<GraphicalViolation> Validate(string body, string? declaration = null) => Collect(GraphicalXml.Parse(body), declaration, fresh: true);

    /// <summary>Checks an edit: TypeList repair, differential validation, element and connection removal guard.</summary>
    public static GraphicalCheckResult Check(string? previousBody, string newBody, int? allowRemoval = null, string? declaration = null)
    {
        var newRoot = GraphicalXml.Parse(newBody);
        XElement? oldRoot = null;
        if (previousBody is not null)
        {
            try
            {
                var parsed = GraphicalXml.Parse(previousBody);
                if (parsed.Name.LocalName == "CFC")
                    oldRoot = parsed;
            }
            catch (XmlException) { }
        }

        var repairs = new List<string>();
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
        var before = oldRoot is null ? [] : Collect(oldRoot, declaration, fresh: false);
        var after = Collect(newRoot, declaration, fresh: oldRoot is null);
        return GraphicalRules.Result(body, before, after, repairs, Removal(oldRoot, newRoot, allowRemoval));
    }

    private static XElement? Data(XElement? root) => root?.Element("XmlArchive")?.Element("Data")?.Element("o");

    private static List<XElement> Items(XElement? root)
        => Field(Field(Data(root), "Items"), "InnerList") is { Name.LocalName: "l2" } list ? list.Elements("o").ToList() : [];

    /// <param name="fresh">No stored body exists: a connection that dangles (its pin Id belongs to no object) is only a
    /// warning, because TwinCAT stores such connections itself. In an edit it is refused when the edit introduces it.</param>
    private static List<GraphicalViolation> Collect(XElement root, string? declaration, bool fresh)
    {
        var found = new List<GraphicalViolation>();
        var hashes = new Dictionary<XElement, string>();
        var data = Data(root);

        void Add(string rule, GraphicalRuleAction action, XElement owner, string detail, string message, string? suffix = null)
        {
            if (!hashes.TryGetValue(owner, out var hash))
                hashes[owner] = hash = ContentHash(owner);
            var element = Describe(owner);
            found.Add(new GraphicalViolation(rule, action, element.Length > 0 ? element : "body", message)
            {
                Path = PathOf(owner, data) + (suffix is null ? "" : "/" + suffix),
                Detail = detail,
                Content = hash,
                // A connection is named by its pins; a changed pin is already in the detail of the violation.
                Subject = TypeOf(owner) == "CFCConnection" ? "connection" : GraphicalViolation.SubjectOf(element),
            });
        }

        if (root.Name.LocalName != "CFC" || data is null || TypeOf(data) != "CFCImplementationObject")
        {
            Add("structure", GraphicalRuleAction.Enforce, root, "data", "the body has no XmlArchive/Data/o of type CFCImplementationObject.");
            return found;
        }
        if (root.Element("XmlArchive")?.Element("TypeList") is null)
            Add("structure", GraphicalRuleAction.Enforce, root, "typelist", "the body has no XmlArchive/TypeList.");
        var items = Items(root);
        if (Field(Field(data, "Items"), "InnerList") is not { Name.LocalName: "l2" })
            Add("structure", GraphicalRuleAction.Enforce, data, "items", "the body has no Items list.");

        // Form of values, list typing, Bounds.
        foreach (var o in data.DescendantsAndSelf("o"))
        {
            foreach (var list in o.Elements("l2"))
            {
                if (ListTypingFault(list) is { } fault)
                    Add("list-typing", GraphicalRuleAction.Enforce, o, fault.Detail, fault.Message, (string?)list.Attribute("n"));
            }
            var type = TypeOf(o);
            foreach (var v in o.Elements("v"))
            {
                if ((string?)v.Attribute("n") is not { } n || !FieldClasses.TryGetValue(n, out var kind))
                    continue;
                var value = ValueOf(v);
                if (!HasForm(kind, value))
                    Add("lexical", GraphicalRuleAction.Enforce, o, n, $"{n} is '{(value.Length > 40 ? value[..40] + "..." : value)}'; it must be {FormName(kind)}.");
                else if (n == "Bounds" && !BoundsForm.IsMatch(value))
                    Add("bounds", GraphicalRuleAction.Enforce, o, "form", $"Bounds is {value}; it must be four integers in quotes, \"x, y, width, height\".");
                else if (n == "Bounds" && type is not null && ZeroBounds.Contains(type) && value != NoBounds)
                    // XAE stores non-zero bounds of pins and texts as sent and builds the same logic (reaction table).
                    Add("bounds", GraphicalRuleAction.WarnWhenIntroduced, o, "zero", $"a {type} has Bounds {value}; TwinCAT stores {NoBounds} for pins, texts and connections, and ignores the value.");
            }
        }

        // One Id space; -1L and the sentinels at the top of the Int32 range are not checked.
        var firstId = new Dictionary<long, XElement>();
        foreach (var v in data.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id" && v.Parent is { Name.LocalName: "o" }))
        {
            if (!TryParseId(ValueOf(v), out var id) || id == -1 || id >= 2147483646)
                continue;
            if (firstId.TryGetValue(id, out var earlier))
            {
                // Connections name pins by Id, so two pins with one Id wire the wrong pin. An Id shared by an element and
                // a text XAE stores and builds unchanged (reaction table): a warning.
                var pins = IsPin(v.Parent!) || IsPin(earlier.Parent!);
                Add("duplicate-id", pins ? GraphicalRuleAction.Enforce : GraphicalRuleAction.WarnWhenIntroduced, v.Parent!, id.ToString(CultureInfo.InvariantCulture),
                    $"Id {id}L is also used by {Describe(earlier.Parent!)}; elements, pins, texts and connections share one Id space" +
                    (pins ? ", and connections name pins by Id." : "."));
            }
            else
                firstId[id] = v;
        }

        // Pins and the element each belongs to.
        var elementOf = new Dictionary<XElement, int>();
        for (var i = 0; i < items.Count; i++)
        {
            foreach (var o in items[i].DescendantsAndSelf("o"))
                elementOf[o] = i;
        }
        var inputs = new Dictionary<string, int>(StringComparer.Ordinal);
        var outputs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var o in data.Descendants("o"))
        {
            var type = TypeOf(o);
            if (type is null || FieldValue(o, "Id") is not { } pinId)
                continue;
            if (InputPins.Contains(type))
                inputs.TryAdd(pinId, elementOf.GetValueOrDefault(o, -1));
            else if (OutputPins.Contains(type))
                outputs.TryAdd(pinId, elementOf.GetValueOrDefault(o, -1));
        }

        var allIds = data.Descendants("v").Where(v => (string?)v.Attribute("n") == "Id").Select(ValueOf).ToHashSet(StringComparer.Ordinal);
        bool Dangles(string pinId) => !allIds.Contains(pinId);
        GraphicalRuleAction ConnectionAction(string pinId) => fresh && Dangles(pinId) ? GraphicalRuleAction.Warn : GraphicalRuleAction.Enforce;

        var connected = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            switch (TypeOf(item))
            {
                case "CFCConnection":
                    var source = FieldValue(item, "SourcePinId") ?? "";
                    var dest = FieldValue(item, "DestPinId") ?? "";
                    if (!outputs.TryGetValue(source, out var from))
                        Add("connection", ConnectionAction(source), item, "source " + source,
                            $"the connection starts at {source}, which is not an output pin{(inputs.ContainsKey(source) ? " (it is an input pin)" : Dangles(source) ? " (no object has this Id)" : "")}.");
                    if (!inputs.TryGetValue(dest, out var to))
                        Add("connection", ConnectionAction(dest), item, "dest " + dest,
                            $"the connection ends at {dest}, which is not an input pin{(outputs.ContainsKey(dest) ? " (it is an output pin)" : Dangles(dest) ? " (no object has this Id)" : "")}.");
                    else if (connected.TryGetValue(dest, out var other))
                        Add("one-per-input", GraphicalRuleAction.Enforce, item, dest,
                            $"input pin {dest} already has a connection ({Describe(other)}); an input takes one connection.");
                    else
                        connected[dest] = item;
                    if (outputs.ContainsKey(source) && inputs.ContainsKey(dest) && from > to && from >= 0 && to >= 0)
                        Add("feedback", GraphicalRuleAction.Warn, item, "",
                            $"the connection runs backward in the element order (from element {from + 1} to element {to + 1}): feedback, the value comes from the previous cycle.");
                    break;

                case "CFCBoxElement":
                    int Count(string list) => Field(Field(item, list), "InnerList") is { Name.LocalName: "l2" } l ? l.Elements().Count() : 0;
                    var (ins, outs, texts) = (Count("Inputs"), Count("Outputs"), Count("Texts"));
                    // Too few texts leave the POU unbound in XAE; one more XAE stores and builds unchanged (reaction table).
                    if (texts < ins + outs + 2)
                        Add("box-texts", GraphicalRuleAction.Enforce, item, $"{texts}/{ins}/{outs}",
                            $"the box has {texts} texts for {ins} input(s) and {outs} output(s); it needs one per pin plus the type and the instance ({ins + outs + 2}). XAE leaves such a POU unbound.");
                    else if (texts > ins + outs + 2)
                        Add("box-texts", GraphicalRuleAction.WarnWhenIntroduced, item, $"{texts}/{ins}/{outs}",
                            $"the box has {texts} texts for {ins} input(s) and {outs} output(s); TwinCAT stores {ins + outs + 2} (one per pin, the type and the instance) and ignores the rest.");
                    if (declaration is not null && FieldValue(item, "KindOfCall") == "FunctionBlock" && BoxTexts(item) is { Count: > 0 } boxTexts &&
                        boxTexts[^1].Trim() is { Length: > 0 } instance && instance != "???" &&
                        !Regex.IsMatch(declaration, $@"(?<![A-Za-z0-9_]){Regex.Escape(instance.Split('.')[0])}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        Add("instance", GraphicalRuleAction.Warn, item, instance, $"instance {instance} is not declared in the POU.");
                    break;

                case "CFCComposerElement":
                {
                    // Texts: the member names in input order, then the structure type (probe 9). An empty type does not
                    // build; the type first builds other logic.
                    var members = Field(Field(item, "Inputs"), "InnerList") is { Name.LocalName: "l2" } l ? l.Elements().Count() : 0;
                    var composerTexts = BoxTexts(item);
                    if (composerTexts.Count != members + 1 || composerTexts[^1].Trim().Length == 0)
                        Add("composer-texts", GraphicalRuleAction.Enforce, item, $"{composerTexts.Count}/{members}",
                            $"the composer has the texts [{string.Join(", ", composerTexts)}] for {members} input(s); it needs the member names in input order, then the structure type ({members + 1} texts, the last not empty).");
                    break;
                }

                case "CFCSelectorElement":
                {
                    // Texts: the structure type, then the member names in output order (probe 9).
                    var members = Field(Field(item, "Outputs"), "InnerList") is { Name.LocalName: "l2" } l ? l.Elements().Count() : 0;
                    var selectorTexts = BoxTexts(item);
                    if (selectorTexts.Count != members + 1 || selectorTexts[0].Trim().Length == 0)
                        Add("selector-texts", GraphicalRuleAction.Enforce, item, $"{selectorTexts.Count}/{members}",
                            $"the selector has the texts [{string.Join(", ", selectorTexts)}] for {members} output(s); it needs the structure type first, then the member names in output order ({members + 1} texts, the first not empty).");
                    break;
                }
            }
        }

        // Overlapping elements: a warning only when the edit introduces one.
        var positions = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var item in items.Where(i => TypeOf(i) != "CFCConnection"))
        {
            if (FieldValue(item, "Bounds") is not { } bounds || BoundsForm.Match(bounds) is not { Success: true } m)
                continue;
            var at = $"{m.Groups[1].Value},{m.Groups[2].Value}";
            if (positions.TryGetValue(at, out var other))
                Add("overlap", GraphicalRuleAction.WarnWhenIntroduced, item, at, $"the element is at {at}, the same position as {Describe(other)}.");
            else
                positions[at] = item;
        }

        CheckTypeList(root, data, FieldClasses, (key, name, message) =>
            Add("typelist", GraphicalRuleAction.Enforce, root.Element("XmlArchive")!.Element("TypeList")!, key, message, name));
        return found;
    }

    private static bool IsPin(XElement o) => TypeOf(o) is { } type && (InputPins.Contains(type) || OutputPins.Contains(type));

    private static List<string> BoxTexts(XElement box)
        => Field(Field(box, "Texts"), "InnerList") is { Name.LocalName: "l2" } l
            ? l.Elements("o").Select(t => Unquote(FieldValue(t, "Text"))).ToList()
            : [];

    private static string Describe(XElement o)
    {
        var type = TypeOf(o);
        var id = FieldValue(o, "Id") is { Length: > 0 } v ? $" id {v}" : "";
        string TextOf(XElement e) => Unquote(FieldValue(Field(e, "Text"), "Text"));
        return type switch
        {
            "CFCImplementationObject" => "",
            "CFCBoxElement" => $"box {string.Join(" ", BoxTexts(o).TakeLast(2).Where(t => t.Length > 0))}{id}",
            "CFCInputElement" => $"input {TextOf(o)}{id}",
            "CFCOutputElement" => $"output {TextOf(o)}{id}",
            "CFCReturnElement" => $"return{id}",
            "CFCJumpElement" => $"jump {TextOf(o)}{id}",
            "CFCLabelElement" => $"label {TextOf(o)}{id}",
            "CFCCommentElement" => $"comment{id}",
            "CFCConnection" => $"connection {FieldValue(o, "SourcePinId")} -> {FieldValue(o, "DestPinId")}{id}",
            "CFCComposerElement" => $"composer {BoxTexts(o).LastOrDefault()}{id}",
            "CFCSelectorElement" => $"selector {BoxTexts(o).FirstOrDefault()}{id}",
            "CFCSourceConnectionMark" => $"source mark {TextOf(o)}{id}",
            "CFCSinkConnectionMark" => $"sink mark {TextOf(o)}{id}",
            null => o.Name.LocalName == "TypeList" ? "TypeList" : $"<{o.Name.LocalName}>",
            _ => type + id,
        };
    }

    private static GraphicalRemovalReport Removal(XElement? oldRoot, XElement newRoot, int? allowRemoval)
    {
        if (oldRoot is null)
            return GraphicalRemovalReport.From(0, [], [], allowRemoval);
        static (List<string> Elements, int Connections) Measure(XElement root)
        {
            var all = Items(root);
            var elements = all.Where(i => TypeOf(i) != "CFCConnection").Select(e => Describe(e) is var d && d.Contains(" id ") ? d[..d.LastIndexOf(" id ", StringComparison.Ordinal)] : d).ToList();
            return (elements, all.Count(i => TypeOf(i) == "CFCConnection"));
        }
        var before = Measure(oldRoot);
        var after = Measure(newRoot);
        var items = new List<string>();
        var elementDrop = Math.Max(0, before.Elements.Count - after.Elements.Count);
        var connectionDrop = Math.Max(0, before.Connections - after.Connections);
        if (elementDrop > 0)
            items.Add($"{before.Elements.Count} -> {after.Elements.Count} elements (no longer there: {GraphicalRemovalReport.Names(GraphicalRemovalReport.Lost(before.Elements, after.Elements))})");
        if (connectionDrop > 0)
            items.Add($"{before.Connections} -> {after.Connections} connections");
        return GraphicalRemovalReport.From(elementDrop + connectionDrop, items, [], allowRemoval);
    }
}
