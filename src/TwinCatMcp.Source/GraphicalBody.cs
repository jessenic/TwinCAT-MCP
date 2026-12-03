using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>Why a text is not a graphical body.</summary>
public enum GraphicalBodyError
{
    /// <summary>The text is not well-formed XML (or does not start with '&lt;').</summary>
    NotXml,

    /// <summary>The text is XML, but its root element is not a graphical storage format (NWL, CFC, SFC), or not the one expected.</summary>
    WrongRoot,
}

/// <summary>A text that cannot be used as a graphical body; <see cref="Error"/> says why.</summary>
public sealed class GraphicalBodyException(GraphicalBodyError error, string message, Exception? inner = null) : FormatException(message, inner)
{
    public GraphicalBodyError Error { get; } = error;
}

/// <summary>
/// A parsed graphical body (NWL for FBD/LD, CFC, SFC): its root, language and archive, with the comparison forms
/// used to verify writes.
///
/// <list type="bullet">
/// <item><see cref="Canonical(XElement)"/>: the same model gives the same text. Layout whitespace is dropped (a
/// whitespace-only text node, only where its parent has child elements), each list item gets its type from its own
/// <c>t</c> or the list's <c>cet</c>, the named fields of an object are compared as a map (sorted by name), lists stay in
/// order, the TypeList is a set, attributes are sorted and line ends in values are LF.</item>
/// <item><see cref="SemanticFingerprint"/>: the canonical form without layout (bounds, canvas size, routing) and with
/// Ids replaced by their order of first appearance. Two bodies with the same fingerprint have the same logic.</item>
/// <item><see cref="StrictDifferences"/>: the bodies without layout whitespace compared as they are: field order, list
/// typing, raw values and Ids. Used to report what the canonical comparison does not look at.</item>
/// </list>
/// </summary>
public sealed class GraphicalBody
{
    /// <summary>Root elements of graphical bodies, spelled as TwinCAT writes them (element names are case-sensitive).</summary>
    public static readonly IReadOnlyList<string> StorageFormats = ["NWL", "CFC", "SFC"];

    // Fields that only place things on the canvas.
    private static readonly HashSet<string> LayoutFields = new(StringComparer.Ordinal)
    {
        "Bounds", "PageArea", "CanvasWidth", "CanvasHeight", "AutoSizeCanvas", "RoutingPathTable",
    };

    // Fields whose value names an element; all share one Id space.
    private static readonly HashSet<string> IdFields = new(StringComparer.Ordinal)
    {
        "Id", "SourcePinId", "DestPinId", "ElementGroupId", "OwningPageId",
    };

    // Allocator state for VarIds; it says nothing about the logic.
    private static readonly HashSet<string> CounterFields = new(StringComparer.Ordinal) { "BranchCounter" };

    private GraphicalBody(XElement root)
    {
        Root = root;
        Data = root.Element("XmlArchive")?.Element("Data")?.Element("o");
        TypeList = (root.Element("XmlArchive")?.Element("TypeList")?.Elements("Type") ?? [])
            .Select(t => new KeyValuePair<string, string>((string?)t.Attribute("n") ?? "", t.Value))
            .ToList();
        Language = root.Name.LocalName == "NWL"
            ? ViewModeOf(Data).StartsWith("Ld", StringComparison.OrdinalIgnoreCase) ? "LD" : "FBD"
            : root.Name.LocalName.ToUpperInvariant();
    }

    /// <summary>The root element (whitespace kept as parsed).</summary>
    public XElement Root { get; }

    /// <summary>NWL, CFC or SFC.</summary>
    public string RootTag => Root.Name.LocalName;

    /// <summary>FBD or LD for NWL (from DefaultViewMode), otherwise the root tag.</summary>
    public string Language { get; }

    /// <summary>The archive's top object (<c>XmlArchive/Data/o</c>), or null when the body has none.</summary>
    public XElement? Data { get; }

    /// <summary>The TypeList entries in stored order: type name and GUID.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> TypeList { get; }

    /// <summary>TypeList entries that disagree with <see cref="ArchiveTypeCatalog"/>.</summary>
    public IReadOnlyList<string> TypeListIssues() => ArchiveTypeCatalog.Check(TypeList);

    /// <summary>The text starts with '&lt;' (after a byte order mark and whitespace): it is meant as XML, not ST.</summary>
    public static bool LooksLikeXml(string? text) => text is not null && TrimStart(text).StartsWith('<');

    /// <summary>
    /// Parses a graphical body. Throws <see cref="GraphicalBodyException"/>: <see cref="GraphicalBodyError.NotXml"/> for
    /// text that is not well-formed XML, <see cref="GraphicalBodyError.WrongRoot"/> for a root other than NWL, CFC or SFC
    /// (a lower-case <c>nwl</c> included) or other than <paramref name="expectedRoot"/>.
    /// </summary>
    public static GraphicalBody Parse(string? text, string? expectedRoot = null)
    {
        if (!LooksLikeXml(text))
            throw new GraphicalBodyException(GraphicalBodyError.NotXml, "The body is not XML: it does not start with '<'.");

        XElement root;
        try
        {
            root = ParseElement(text!);
        }
        catch (XmlException ex)
        {
            throw new GraphicalBodyException(GraphicalBodyError.NotXml, $"The body is not well-formed XML ({ex.Message}).", ex);
        }

        var name = root.Name.LocalName;
        if (!StorageFormats.Contains(name, StringComparer.Ordinal))
        {
            var meant = StorageFormats.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
            throw new GraphicalBodyException(GraphicalBodyError.WrongRoot, meant is not null
                ? $"The root element is <{name}>; it must be <{meant}> (element names are case-sensitive)."
                : $"The root element is <{name}>; a graphical body has <NWL>, <CFC> or <SFC>.");
        }
        if (expectedRoot is not null && !string.Equals(name, expectedRoot, StringComparison.Ordinal))
            throw new GraphicalBodyException(GraphicalBodyError.WrongRoot, $"The root element is <{name}>; this body is stored as <{expectedRoot}>.");
        return new GraphicalBody(root);
    }

    /// <summary>Parses a graphical body; null with the reason in <paramref name="error"/> when it is not one.</summary>
    public static GraphicalBody? TryParse(string? text, out GraphicalBodyException? error)
    {
        try
        {
            error = null;
            return Parse(text);
        }
        catch (GraphicalBodyException ex)
        {
            error = ex;
            return null;
        }
    }

    /// <summary>
    /// The name of the first element, read with an XML reader (so an XML declaration, comments and single-quoted
    /// attributes are handled); for text that is not well-formed up to there, the name after the first '&lt;'. Null for
    /// text that does not start with '&lt;' (Structured Text).
    /// </summary>
    public static string? RootTagOf(string? text)
    {
        if (!LooksLikeXml(text))
            return null;
        var trimmed = TrimStart(text!);
        try
        {
            using var reader = XmlReader.Create(new StringReader(trimmed), ReaderSettings);
            if (reader.MoveToContent() == XmlNodeType.Element)
                return reader.LocalName;
        }
        catch (XmlException)
        {
            // Fall through to the lexical reading below.
        }

        var at = 0;
        while (at < trimmed.Length && trimmed[at] == '<' && (Starts(trimmed, at, "<?") || Starts(trimmed, at, "<!--")))
        {
            var end = Starts(trimmed, at, "<?") ? trimmed.IndexOf("?>", at, StringComparison.Ordinal) + 2 : trimmed.IndexOf("-->", at, StringComparison.Ordinal) + 3;
            if (end < at + 2)
                return null;
            at = end;
            while (at < trimmed.Length && char.IsWhiteSpace(trimmed[at]))
                at++;
        }
        if (at >= trimmed.Length || trimmed[at] != '<')
            return null;
        var nameEnd = at + 1;
        while (nameEnd < trimmed.Length && (char.IsLetterOrDigit(trimmed[nameEnd]) || trimmed[nameEnd] is '_' or '-' or '.' or ':'))
            nameEnd++;
        return nameEnd > at + 1 ? trimmed[(at + 1)..nameEnd] : null;
    }

    // ---- comparison forms ----------------------------------------------------------------------------------

    /// <summary>The canonical text of this body.</summary>
    public string Canonical() => Canonical(Root);

    /// <summary>Canonical text of any archive element (see the class summary); the input is not changed.</summary>
    public static string Canonical(XElement element) => GraphicalXml.Serialize(CanonicalTree(element), canonical: true);

    /// <summary>Hex SHA-256 of the canonical form with layout removed and Ids numbered by first appearance.</summary>
    public string SemanticFingerprint()
    {
        var tree = CanonicalTree(Root);
        foreach (var field in tree.Descendants().Where(e => (string?)e.Attribute("n") is { } n && (LayoutFields.Contains(n) || CounterFields.Contains(n))).ToList())
            field.Remove();

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var varIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in tree.Descendants("v"))
        {
            var n = (string?)value.Attribute("n");
            var map = n is null ? null : IdFields.Contains(n) ? ids : n == "VarId" ? varIds : null;
            if (map is null)
                continue;
            if (!map.TryGetValue(value.Value, out var number))
                map[value.Value] = number = $"#{map.Count + 1}";
            value.Value = number;
        }
        return PlcCodeComparison.Sha256(GraphicalXml.Serialize(tree, canonical: true));
    }

    /// <summary>
    /// What differs between two bodies once layout whitespace is removed, compared strictly: element and field
    /// order, attributes, list typing, raw values (line ends included) and Ids. Empty when they are the same text
    /// apart from layout. At most <paramref name="max"/> differences, each with its path.
    /// </summary>
    public static IReadOnlyList<string> StrictDifferences(string left, string right, int max = 20)
    {
        var differences = new List<string>();
        XElement a, b;
        try
        {
            (a, b) = (ParseElement(left), ParseElement(right));
        }
        catch (XmlException ex)
        {
            return [$"The bodies cannot be compared: {ex.Message}"];
        }
        GraphicalXml.StripLayout(a);
        GraphicalXml.StripLayout(b);
        Compare(a, b, Step(a, 1), differences, max);
        return differences;
    }

    private static XElement CanonicalTree(XElement source)
    {
        var tree = new XElement(source);
        GraphicalXml.StripLayout(tree);

        foreach (var text in tree.DescendantNodes().OfType<XText>())
        {
            if (text.Value.Contains('\r'))
                text.Value = text.Value.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        // List typing: an item's type from its own t, else from the list's cet.
        foreach (var list in tree.DescendantsAndSelf("l2").Where(l => l.Attribute("cet") is not null).ToList())
        {
            var cet = (string)list.Attribute("cet")!;
            foreach (var item in list.Elements().Where(e => e.Name.LocalName != "n" && e.Attribute("t") is null))
                item.SetAttributeValue("t", cet);
            list.Attribute("cet")!.Remove();
        }

        // Named fields as a map.
        foreach (var obj in tree.DescendantsAndSelf("o").ToList())
        {
            var fields = obj.Elements().ToList();
            var names = fields.Select(f => (string?)f.Attribute("n")).ToList();
            if (fields.Count < 2 || names.Any(n => n is null) || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
                continue;
            foreach (var field in fields)
                field.Remove();
            obj.Add(fields.OrderBy(f => (string)f.Attribute("n")!, StringComparer.Ordinal));
        }

        // The TypeList as a set.
        foreach (var typeList in tree.DescendantsAndSelf("TypeList").ToList())
        {
            var entries = typeList.Elements().ToList();
            foreach (var entry in entries)
                entry.Remove();
            typeList.Add(entries.OrderBy(e => (string?)e.Attribute("n"), StringComparer.Ordinal).ThenBy(e => e.Value, StringComparer.Ordinal));
        }

        foreach (var element in tree.DescendantsAndSelf())
        {
            var attributes = element.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).ToList();
            element.ReplaceAttributes(attributes);
        }
        return tree;
    }

    private static void Compare(XElement a, XElement b, string path, List<string> differences, int max)
    {
        if (differences.Count >= max)
            return;
        if (a.Name != b.Name)
        {
            differences.Add($"{path}: element <{a.Name.LocalName}> against <{b.Name.LocalName}>.");
            return;
        }

        var attributesA = a.Attributes().Select(x => $"{x.Name}={x.Value}").ToList();
        var attributesB = b.Attributes().Select(x => $"{x.Name}={x.Value}").ToList();
        if (!attributesA.SequenceEqual(attributesB))
        {
            differences.Add(attributesA.Order().SequenceEqual(attributesB.Order())
                ? $"{path}: attribute order differs ({string.Join(" ", attributesA)} against {string.Join(" ", attributesB)})."
                : $"{path}: attributes differ ({string.Join(" ", attributesA)} against {string.Join(" ", attributesB)}).");
            if (differences.Count >= max)
                return;
        }

        if (!a.HasElements && !b.HasElements)
        {
            var (valueA, valueB) = (RawText(a), RawText(b));
            if (!string.Equals(valueA, valueB, StringComparison.Ordinal))
                differences.Add($"{path}: value {Show(valueA)} against {Show(valueB)}.");
            else if (a.IsEmpty != b.IsEmpty && valueA.Length == 0)
                differences.Add($"{path}: written as {(a.IsEmpty ? "an empty-element tag" : "start and end tag")} against {(b.IsEmpty ? "an empty-element tag" : "start and end tag")}.");
            return;
        }

        var childrenA = a.Elements().ToList();
        var childrenB = b.Elements().ToList();
        if (childrenA.Count != childrenB.Count)
            differences.Add($"{path}: {childrenA.Count} child elements against {childrenB.Count}.");
        for (var i = 0; i < Math.Min(childrenA.Count, childrenB.Count) && differences.Count < max; i++)
            Compare(childrenA[i], childrenB[i], path + "/" + Step(childrenA[i], i + 1), differences, max);
    }

    private static string RawText(XElement element) => string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value));

    private static string Step(XElement element, int position)
        => (string?)element.Attribute("n") is { } n ? $"{element.Name.LocalName}[{n}]" : $"{element.Name.LocalName}[#{position}]";

    private static string Show(string value)
    {
        var shown = value.Replace("\r", "\\r").Replace("\n", "\\n");
        return "'" + (shown.Length > 60 ? shown[..60] + "..." : shown) + "'";
    }

    private static string ViewModeOf(XElement? data)
    {
        var value = data?.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == "DefaultViewMode")?.Value ?? "";
        return value.Trim().Trim('"');
    }

    private static readonly XmlReaderSettings ReaderSettings = new() { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = false };

    /// <summary>Parses the text into its root element, keeping every text node.</summary>
    internal static XElement ParseElement(string text)
    {
        using var reader = XmlReader.Create(new StringReader(TrimStart(text).TrimEnd()), ReaderSettings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root!;
    }

    private static string TrimStart(string text) => text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

    private static bool Starts(string text, int at, string token) => string.CompareOrdinal(text, at, token, 0, token.Length) == 0;
}
