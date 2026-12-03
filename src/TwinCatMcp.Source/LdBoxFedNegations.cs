using System.Globalization;
using System.Xml.Linq;
using static TwinCatMcp.Source.GraphicalRules;

namespace TwinCatMcp.Source;

/// <summary>
/// Negations on a box input that another box feeds, in LD (docs/GRAPHICAL_PROBES.md, section 14.1). Both builds compile
/// them, but TwinCAT 3.1.4024's LD PLCopen export drops them or moves them to another pin, and its LD PLCopen import
/// stores the POU without them (measured on 3.1.4024.78). So such a negation does not survive a PLCopen round trip
/// on 3.1.4024, and the POU then builds as different logic.
/// </summary>
public static class LdBoxFedNegations
{
    private static readonly HashSet<string> BoxTypes = new(StringComparer.Ordinal) { "BoxTreeBox", "BoxTreeAssign" };

    /// <summary>
    /// The box-fed negations of a stored FBD/LD body (NWL) shown in LD, as "network 2: AND input 1". Empty for FBD,
    /// for a body that is not NWL and for one that cannot be read. Both encodings count: the negation in the feeding
    /// box's Flags and the one in the InputFlags entry of the box it feeds.
    /// </summary>
    public static IReadOnlyList<string> InNwl(string? body)
    {
        if (!NwlNetworks.IsNwl(body))
            return [];
        XElement root;
        try
        {
            root = GraphicalXml.Parse(body!);
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }
        var data = root.Element("XmlArchive")?.Element("Data")?.Element("o");
        if (!string.Equals(Unquote(FieldValue(data, "DefaultViewMode")).Trim(), "Ld", StringComparison.OrdinalIgnoreCase))
            return [];
        var found = new List<string>();
        var networks = Field(data, "NetworkList") is { Name.LocalName: "l2" } list ? list.Elements("o").ToList() : [];
        for (var n = 0; n < networks.Count; n++)
        {
            foreach (var box in networks[n].Descendants("o").Where(o => BoxTypes.Contains(TypeOf(o) ?? "")))
            {
                var inputs = Field(box, "InputItems") is { Name.LocalName: "l2" } items ? items.Elements().ToList() : [];
                var slots = Field(box, "InputFlags") is { Name.LocalName: "l2" } flags ? flags.Elements().ToList() : [];
                for (var i = 0; i < inputs.Count; i++)
                {
                    var input = inputs[i];
                    if (input.Name != "o" || !BoxTypes.Contains(TypeOf(input) ?? ""))
                        continue;
                    var slot = i < slots.Count && slots[i].Name == "o" ? slots[i] : null;
                    if (Negated(Field(input, "Flags")) || Negated(slot))
                        found.Add($"network {n + 1}: {Unquote(FieldValue(box, "BoxType")).Trim()} input {i + 1}");
                }
            }
        }
        return found;
    }

    /// <summary>
    /// The box-fed negations of a PLCopen LD body (the &lt;LD&gt; element), as "AND In1": a negated block input fed by
    /// another block (the 3.1.4024 import drops it, measured), and the shapes the 3.1.4026 LD export gives the same
    /// network: a negated input fed by a parallel branch (the OR box became parallel contacts) and a negated block
    /// output (the AND box became a series contact). What the 3.1.4024 import does with these two was not measured, so
    /// they count too. A negated input fed by one contact or variable does not count.
    /// </summary>
    public static IReadOnlyList<string> InPlcOpenLd(XElement ld)
    {
        var byId = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in ld.Descendants())
        {
            if (element.Attribute("localId") is { } id)
                byId.TryAdd(id.Value, element);
        }
        var blocks = ld.Descendants().Where(e => e.Name.LocalName == "block").ToList();
        var found = new List<string>();
        foreach (var block in blocks)
        {
            var type = (string?)block.Attribute("typeName") ?? "?";
            foreach (var variable in Variables(block, "inputVariables"))
            {
                if (!IsTrue(variable.Attribute("negated")))
                    continue;
                var connections = variable.Elements().Where(e => e.Name.LocalName == "connectionPointIn")
                    .Elements().Where(e => e.Name.LocalName == "connection").ToList();
                var fromBlock = connections.Any(c => (string?)c.Attribute("refLocalId") is { } from && byId.TryGetValue(from, out var source) &&
                                                     source.Name.LocalName == "block");
                if (fromBlock || connections.Count > 1)
                    found.Add($"{type} {(string?)variable.Attribute("formalParameter") ?? "input"}");
            }
        }
        foreach (var block in blocks)
        {
            var type = (string?)block.Attribute("typeName") ?? "?";
            foreach (var variable in Variables(block, "outputVariables").Where(v => IsTrue(v.Attribute("negated"))))
                found.Add($"{type} output {((string?)variable.Attribute("formalParameter"))?.Trim()}".TrimEnd());
        }
        return found;

        static IEnumerable<XElement> Variables(XElement block, string list)
            => block.Elements().Where(e => e.Name.LocalName == list).Elements().Where(e => e.Name.LocalName == "variable");

        static bool IsTrue(XAttribute? a) => a is not null && (a.Value == "true" || a.Value == "1");
    }

    /// <summary>
    /// The box-fed negations of every LD body below a PLCopen element (a POU with its actions, transitions, methods and
    /// properties), prefixed with the part that holds them when it is not the POU's own body.
    /// </summary>
    public static IReadOnlyList<string> InPlcOpenElement(XElement owner)
    {
        var found = new List<string>();
        foreach (var ld in owner.Descendants().Where(e => e.Name.LocalName == "LD" && e.Parent?.Name.LocalName == "body"))
        {
            var part = ld.Parent!.Parent;
            var prefix = part is null || part == owner ? "" : $"{part.Name.LocalName} {(string?)part.Attribute("name") ?? ""}: ";
            found.AddRange(InPlcOpenLd(ld).Select(n => prefix + n));
        }
        return found;
    }

    private static bool Negated(XElement? flagsObject)
        => flagsObject is { Name.LocalName: "o" } &&
           int.TryParse(FieldValue(flagsObject, "Flags"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var flags) &&
           (flags & NwlFlags.ModifierMask) == NwlFlags.Negated;
}
