using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>One network of an FBD/LD body.</summary>
/// <param name="Index">1-based position in the body.</param>
/// <param name="Characters">Size of the network's XML as stored.</param>
public sealed record NwlNetworkInfo(int Index, string? Title, string? Label, string? Comment, int Characters);

/// <summary>A box whose parallel lists do not line up.</summary>
/// <param name="Network">1-based network number.</param>
/// <param name="Key">Identity of the issue without the network number.</param>
public sealed record NwlIssue(int Network, string Key, string Message);

/// <summary>
/// Reads and edits single networks of an FBD/LD body (TwinCAT's NWL archive) so a large diagram can be changed
/// without sending the whole body: the networks are the &lt;o&gt; children of the root object's NetworkList. Pure XML
/// work; everything outside the touched network is kept as it was, text node for text node.
/// </summary>
public static class NwlNetworks
{
    public static bool IsNwl(string? implementation)
        => string.Equals(GraphicalCodeRenderer.RootTag(implementation), "NWL", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<NwlNetworkInfo> List(string bodyXml)
    {
        var (_, list) = Load(bodyXml);
        return Networks(list).Select((n, i) => new NwlNetworkInfo(i + 1, Value(n, "Title"), Value(n, "Label"), Value(n, "Comment"),
            n.ToString(SaveOptions.DisableFormatting).Length)).ToList();
    }

    /// <summary>The XML of one network (its &lt;o&gt; element), selected by 1-based index or by title.</summary>
    public static string Get(string bodyXml, string selector, bool minify = false)
    {
        var (_, list) = Load(bodyXml);
        var network = Networks(list)[Resolve(list, selector) - 1];
        var xml = network.ToString(SaveOptions.DisableFormatting);
        return minify ? GraphicalXml.Minify(xml) : xml;
    }

    /// <summary>Resolves a selector (1-based index, or a network title or label) to a 1-based index.</summary>
    public static int ResolveIndex(string bodyXml, string selector) => Resolve(Load(bodyXml).List, selector);

    /// <summary>Replaces the selected network with <paramref name="networkXml"/> and returns the new body.</summary>
    public static string Replace(string bodyXml, string selector, string networkXml)
    {
        var (root, list) = Load(bodyXml);
        var replacement = ParseNetwork(networkXml);
        Networks(list)[Resolve(list, selector) - 1].ReplaceWith(replacement);
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Inserts <paramref name="networkXml"/> so that it becomes network number <paramref name="position"/>
    /// (1 = first; count + 1, or 0, = append) and returns the new body.
    /// </summary>
    public static string Insert(string bodyXml, int position, string networkXml)
    {
        var (root, list) = Load(bodyXml);
        var networks = Networks(list);
        if (position == 0)
            position = networks.Count + 1;
        if (position < 1 || position > networks.Count + 1)
            throw new ArgumentException($"Insert position {position} is out of range: the body has {networks.Count} network(s), so 1 to {networks.Count + 1} (or 0 to append).");

        var added = ParseNetwork(networkXml);
        if (networks.Count == 0)
        {
            list.Add(added);
        }
        else if (position <= networks.Count)
        {
            // Reuse the layout text in front of the following network so indentation stays even.
            var next = networks[position - 1];
            var layout = next.PreviousNode as XText;
            next.AddBeforeSelf(added);
            if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                next.AddBeforeSelf(new XText(layout.Value));
        }
        else
        {
            var last = networks[^1];
            var layout = last.PreviousNode as XText;
            last.AddAfterSelf(added);
            if (layout is not null && string.IsNullOrWhiteSpace(layout.Value))
                last.AddAfterSelf(new XText(layout.Value));
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Removes the selected network (and the layout text in front of it) and returns the new body.</summary>
    public static string Delete(string bodyXml, string selector)
    {
        var (root, list) = Load(bodyXml);
        var network = Networks(list)[Resolve(list, selector) - 1];
        if (network.PreviousNode is XText layout && string.IsNullOrWhiteSpace(layout.Value))
            layout.Remove();
        network.Remove();
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// The ST-like view of one network (see <see cref="GraphicalCodeRenderer"/>), with its real number in the header.
    /// </summary>
    public static string? RenderNetwork(string bodyXml, string selector)
    {
        var (root, list) = Load(bodyXml);
        var index = Resolve(list, selector);
        var networks = Networks(list);
        for (var i = 0; i < networks.Count; i++)
        {
            if (i != index - 1)
                networks[i].Remove();
        }
        return GraphicalCodeRenderer.Render(root.ToString(SaveOptions.DisableFormatting))?
            .Replace("// ---- Network 1", $"// ---- Network {index}", StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks every box of a body: the per-input negations are a list (InputFlags) parallel to the inputs
    /// (InputItems), so an input removed or added without its flag moves the negations onto other inputs while
    /// the XML stays valid and the build passes. A null InputFlags (&lt;n n="InputFlags" /&gt;) is valid. Named
    /// inputs (InputParam Names) must match as well, except for operator boxes, which store no names or only EN.
    /// Each issue names the network and the box. A body that is not a readable NWL archive has no issues here.
    /// </summary>
    public static IReadOnlyList<NwlIssue> Validate(string bodyXml)
    {
        var issues = new List<NwlIssue>();
        XElement list;
        try { (_, list) = Load(bodyXml); }
        catch (Exception ex) when (ex is XmlException or FormatException or ArgumentException) { return issues; }

        var number = 0;
        foreach (var network in Networks(list))
        {
            number++;
            ValidateBoxes(network, number, issues);
        }
        return issues;
    }

    private static void ValidateBoxes(XElement network, int number, List<NwlIssue> issues)
    {
        var title = Value(network, "Title");
        var where = $"network {number}{(string.IsNullOrEmpty(title) ? "" : $" '{title}'")}";
        foreach (var box in network.Descendants("o"))
        {
            var items = box.Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "InputItems");
            if (items is null)
                continue;
            var inputCount = items.Elements().Count();
            var name = $"box {Value(box, "BoxType") ?? "?"}{(Value(box.Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == "Instance"), "Operand") is { Length: > 0 } instance ? $" ({instance})" : "")}" +
                       $"{(Value(box, "Id") is { Length: > 0 } id ? $" id {id}" : "")}";

            var flags = box.Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "InputFlags");
            if (flags is not null && flags.Elements().Count() is var flagCount && flagCount != inputCount)
                issues.Add(new NwlIssue(number, $"{title}|{name}|flags {inputCount}/{flagCount}",
                    $"{where}, {name}: {inputCount} input(s) in InputItems but {flagCount} entr{(flagCount == 1 ? "y" : "ies")} in InputFlags; " +
                    "the negation flags no longer line up with the inputs."));

            var names = box.Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == "InputParam")?
                .Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "Names");
            if (names is null)
                continue;
            var nameCount = names.Elements().Count();
            // Operator boxes store no input names, or just EN when they have an enable input.
            var enableOnly = nameCount == 1 && Value(box, "EN") == "true";
            if (nameCount != 0 && nameCount != inputCount && !enableOnly)
                issues.Add(new NwlIssue(number, $"{title}|{name}|names {inputCount}/{nameCount}",
                    $"{where}, {name}: {inputCount} input(s) in InputItems but {nameCount} name(s) in InputParam; " +
                    "the inputs no longer line up with the parameter names."));
        }
    }

    /// <summary>
    /// The issues of <paramref name="newBodyXml"/> that <paramref name="previousBodyXml"/> does not have already
    /// (compared without the network number, which shifts when a network is inserted or deleted).
    /// </summary>
    public static (IReadOnlyList<NwlIssue> Introduced, IReadOnlyList<NwlIssue> Existing) NewIssues(string? previousBodyXml, string newBodyXml)
    {
        var before = (previousBodyXml is null ? [] : Validate(previousBodyXml)).GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.Count());
        var introduced = new List<NwlIssue>();
        var existing = new List<NwlIssue>();
        foreach (var issue in Validate(newBodyXml))
        {
            if (before.TryGetValue(issue.Key, out var left) && left > 0)
            {
                before[issue.Key] = left - 1;
                existing.Add(issue);
            }
            else
            {
                introduced.Add(issue);
            }
        }
        return (introduced, existing);
    }

    private static (XElement Root, XElement List) Load(string bodyXml)
    {
        var root = GraphicalXml.Parse(bodyXml);
        if (!root.Name.LocalName.Equals("NWL", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Networks exist only in FBD/LD (NWL) bodies; this body is <{root.Name.LocalName}>.");
        var list = root.Element("XmlArchive")?.Element("Data")?.Element("o")?
            .Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "NetworkList")
            ?? throw new FormatException("The NWL body has no NetworkList.");
        return (root, list);
    }

    private static List<XElement> Networks(XElement list) => list.Elements("o").ToList();

    private static XElement ParseNetwork(string networkXml)
    {
        XElement network;
        try { network = GraphicalXml.Parse(networkXml); }
        catch (XmlException ex) { throw new ArgumentException($"The network is not well-formed XML ({ex.Message})."); }
        if (network.Name != "o" || network.Elements("l2").All(e => (string?)e.Attribute("n") != "NetworkItems"))
            throw new ArgumentException("A network is one <o> element with a NetworkItems list, as returned when a single network is read. " +
                                        $"Got <{network.Name.LocalName}>.");
        return network;
    }

    private static int Resolve(XElement list, string selector)
    {
        var networks = Networks(list);
        if (string.IsNullOrWhiteSpace(selector))
            throw new ArgumentException("Name the network by its 1-based number or its title.");
        selector = selector.Trim();
        if (int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            if (index < 1 || index > networks.Count)
                throw new ArgumentException($"Network {index} does not exist: the body has {networks.Count} network(s).");
            return index;
        }

        var matches = networks.Select((n, i) => (n, i))
            .Where(x => string.Equals(Value(x.n, "Title"), selector, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Value(x.n, "Label"), selector, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.i + 1).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException($"No network has the title or label '{selector}'. Titles: " +
                                             string.Join(", ", networks.Select((n, i) => $"{i + 1}: '{Value(n, "Title")}'").Take(40)) + "."),
            _ => throw new ArgumentException($"{matches.Count} networks have the title or label '{selector}' (numbers {string.Join(", ", matches)}); use the number."),
        };
    }

    private static string? Value(XElement? o, string name)
    {
        var v = o?.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == name);
        if (v is null)
            return null;
        var value = v.Value;
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\"\"", "\"") : value;
    }
}
