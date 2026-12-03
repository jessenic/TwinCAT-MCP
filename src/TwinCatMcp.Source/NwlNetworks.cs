using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>One network of an FBD/LD body.</summary>
/// <param name="Index">1-based position in the body.</param>
/// <param name="Characters">Size of the network's XML as stored.</param>
public sealed record NwlNetworkInfo(int Index, string? Title, string? Label, string? Comment, int Characters);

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
            GraphicalXml.Serialize(n).Length)).ToList();
    }

    /// <summary>The XML of one network (its &lt;o&gt; element), selected by 1-based index or by title.</summary>
    public static string Get(string bodyXml, string selector, bool minify = false)
    {
        var (_, list) = Load(bodyXml);
        var network = Networks(list)[Resolve(list, selector) - 1];
        var xml = GraphicalXml.Serialize(network);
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
        return GraphicalXml.Serialize(root);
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
        return GraphicalXml.Serialize(root);
    }

    /// <summary>Removes the selected network (and the layout text in front of it) and returns the new body.</summary>
    public static string Delete(string bodyXml, string selector)
    {
        var (root, list) = Load(bodyXml);
        var network = Networks(list)[Resolve(list, selector) - 1];
        if (network.PreviousNode is XText layout && string.IsNullOrWhiteSpace(layout.Value))
            layout.Remove();
        network.Remove();
        return GraphicalXml.Serialize(root);
    }

    /// <summary>
    /// The ST-like view of one network (see <see cref="GraphicalCodeRenderer"/>), with its real number in the header.
    /// </summary>
    public static string? RenderNetwork(string bodyXml, string selector) => RenderNetworkView(bodyXml, selector)?.Text;

    /// <summary>The same, with the count of stored values the view does not show.</summary>
    public static GraphicalView? RenderNetworkView(string bodyXml, string selector)
    {
        var (root, list) = Load(bodyXml);
        var index = Resolve(list, selector);
        var networks = Networks(list);
        for (var i = 0; i < networks.Count; i++)
        {
            if (i != index - 1)
                networks[i].Remove();
        }
        return GraphicalCodeRenderer.RenderView(GraphicalXml.Serialize(root), firstNetworkNumber: index);
    }

    /// <summary>
    /// The 1-based position of the network whose stored Id is <paramref name="id"/> ("4" and "4L" are the same Id).
    /// Null when no network has it; an ArgumentException when several networks have it (then only a position can
    /// name one).
    /// </summary>
    public static int? FindById(string bodyXml, string id)
    {
        var wanted = NormalizeId(id);
        var (_, list) = Load(bodyXml);
        var matches = Networks(list).Select((n, i) => (Id: NormalizeId(Value(n, "Id")), Index: i + 1)).Where(x => x.Id == wanted).ToList();
        return matches.Count switch
        {
            0 => null,
            1 => matches[0].Index,
            _ => throw new ArgumentException($"{matches.Count} networks have the Id '{id}' (numbers {string.Join(", ", matches.Select(m => m.Index))}); name the network by its number instead."),
        };
    }

    /// <summary>"4L", "4" and " 4 " are the same network Id.</summary>
    public static string? NormalizeId(string? id)
    {
        var text = id?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.EndsWith('L') || text.EndsWith('l') ? text[..^1] : text;
    }

    /// <summary>The hash of the network at a 1-based position, as <see cref="NwlNetworkSummary.Hash"/> gives it.</summary>
    public static string NetworkHash(string bodyXml, int index)
    {
        var (_, list) = Load(bodyXml);
        var networks = Networks(list);
        if (index < 1 || index > networks.Count)
            throw new ArgumentException($"Network {index} does not exist: the body has {networks.Count} network(s).");
        return GraphicalBodyInfo.NetworkHash(networks[index - 1]);
    }

    /// <summary>
    /// The view of the network at a 1-based position, numbered <paramref name="number"/> in its header. A dry run
    /// numbers the old and the new version of a moved network the same, so the diff shows only what changed.
    /// </summary>
    public static GraphicalView? RenderNetworkView(string bodyXml, int index, int number)
    {
        var (root, list) = Load(bodyXml);
        var networks = Networks(list);
        if (index < 1 || index > networks.Count)
            throw new ArgumentException($"Network {index} does not exist: the body has {networks.Count} network(s).");
        for (var i = 0; i < networks.Count; i++)
        {
            if (i != index - 1)
                networks[i].Remove();
        }
        return GraphicalCodeRenderer.RenderView(GraphicalXml.Serialize(root), firstNetworkNumber: number);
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
        // "#3" is always the position, for bodies whose titles are numbers themselves.
        var positionOnly = selector.StartsWith('#');
        var isNumber = int.TryParse(positionOnly ? selector[1..] : selector, NumberStyles.None, CultureInfo.InvariantCulture, out var index);
        if (positionOnly && !isNumber)
            throw new ArgumentException($"'{selector}' is not a network position; write # followed by the 1-based number.");

        List<int> matches = positionOnly ? [] : networks.Select((n, i) => (n, i))
            .Where(x => string.Equals(Value(x.n, "Title"), selector, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Value(x.n, "Label"), selector, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.i + 1).ToList();
        if (isNumber)
        {
            var inRange = index >= 1 && index <= networks.Count;
            // A number that is also the title or label of another network must not pick one of the two silently.
            if (matches.Any(m => m != index) && (inRange || matches.Count > 1))
                throw new ArgumentException($"'{selector}' is the position of network {index}{(inRange ? "" : " (which does not exist)")} and also the title or label of network " +
                                            $"{string.Join(", ", matches.Where(m => m != index))}. Write #{(inRange ? index : matches[0])} to select by position.");
            if (inRange)
                return index;
            if (matches.Count == 1)
                return matches[0];
            throw new ArgumentException($"Network {index} does not exist: the body has {networks.Count} network(s).");
        }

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
