using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// Text-level handling of graphical PLC bodies (NWL, SFC, CFC archives): a compact form for transport, the form
/// that is safe to hand to XAE, and a canonical form for comparing what was written with what is stored.
///
/// Layout whitespace is the whitespace-only text between sibling elements. The whitespace inside a leaf element
/// is a value and is never touched: an empty <c>&lt;v&gt;&lt;/v&gt;</c> (an unnamed output of an operator box) and
/// <c>&lt;v&gt;   &lt;/v&gt;</c> are different models.
/// </summary>
public static class GraphicalXml
{
    /// <summary>Parses a graphical body keeping every text node (the archive root carries xml:space="preserve").</summary>
    public static XElement Parse(string xml) => XElement.Parse(xml.Trim(), LoadOptions.PreserveWhitespace);

    /// <summary>
    /// The body without layout whitespace: typically 40 to 50 % of the pretty-printed size. Only whitespace-only text
    /// between child elements is removed; afterwards the ordered sequence of all &lt;v&gt; values is checked against the
    /// input, and an <see cref="InvalidOperationException"/> is thrown if any value changed.
    /// </summary>
    public static string Minify(string xml)
    {
        var root = Parse(xml);
        var before = Values(root);
        StripLayout(root);
        var minified = Serialize(root);
        if (!before.SequenceEqual(Values(Parse(minified)), StringComparer.Ordinal))
            throw new InvalidOperationException("Minifying would change a <v> value; the body is left as it is.");
        return minified;
    }

    /// <summary>The values of all &lt;v&gt; elements in document order.</summary>
    public static IReadOnlyList<string> Values(XElement root)
        => root.DescendantsAndSelf("v").Select(v => string.Concat(v.Nodes().OfType<XText>().Select(t => t.Value))).ToList();

    /// <summary>True when the body has no layout whitespace at all (a minified body).</summary>
    public static bool IsMinified(XElement root) => !LayoutNodes(root).Any();

    /// <summary>
    /// The text to hand to XAE. XAE stores a body that has layout whitespace verbatim, but re-indents one that has
    /// none and in doing so turns every empty leaf value into a whitespace value (measured on 3.1.4024.78 and
    /// 3.1.4026.27: an operator box's empty output name became "\r\n   "). Every element that has child elements
    /// and no text at all therefore gets one line break between its children, which XAE stores as written; empty
    /// leaves stay empty. This is done element by element, so a minified network inside a laid-out body (a single
    /// network read with minifyGraphicalXml and put back) is covered too. A body in which nothing needs a line
    /// break is returned as it was given.
    /// </summary>
    public static string PrepareForWrite(string xml)
    {
        var root = Parse(xml);
        var changed = false;
        foreach (var parent in root.DescendantsAndSelf().Where(e => e.HasElements).ToList())
        {
            // Text beside the child elements is either layout that is already there or mixed content; leave both alone.
            if (parent.Nodes().OfType<XText>().Any())
                continue;
            foreach (var child in parent.Elements().ToList())
                child.AddBeforeSelf(new XText("\n"));
            parent.Add(new XText("\n"));
            changed = true;
        }
        return changed ? Serialize(root) : xml;
    }

    /// <summary>
    /// Canonical text of a body for comparison (<see cref="GraphicalBody.Canonical(XElement)"/>): no layout whitespace,
    /// line ends inside values as LF, an empty element always written as a start and an end tag (<c>&lt;v /&gt;</c> and
    /// <c>&lt;v&gt;&lt;/v&gt;</c> are the same XML), list items typed from their own t or the list's cet, an object's named
    /// fields sorted by name, the TypeList sorted. Two bodies with the same canonical text are the same model; XAE's
    /// re-indentation does not change it, a changed, added or removed value does. Line ends are folded because XAE
    /// and every XML parser fold a raw CRLF in a value to LF. What this hides is reported by
    /// <see cref="GraphicalBody.StrictDifferences"/>.
    /// </summary>
    public static string Canonical(string xml) => GraphicalBody.Canonical(Parse(xml));

    /// <summary>Whether two graphical bodies are the same model; false when either is not well-formed XML.</summary>
    public static bool SameModel(string left, string right)
    {
        try { return string.Equals(Canonical(left), Canonical(right), StringComparison.Ordinal); }
        catch (XmlException) { return false; }
    }

    /// <summary>
    /// Writes an element back to text without changing a value. A line break in a text node is written as CRLF
    /// (the parser folded CRLF and LF to LF, and XAE stores CRLF). A carriage return that survived parsing came
    /// from a character reference (<c>&amp;#xD;</c>); it is written as one again, together with a line feed that
    /// follows it, because a raw CR would be folded away by the next parser and change the value from CRLF to LF.
    /// Empty elements keep their spelling (<c>&lt;v /&gt;</c> or <c>&lt;v&gt;&lt;/v&gt;</c>).
    /// </summary>
    /// <param name="canonical">For comparison only: LF line ends and every empty element as start plus end tag.</param>
    public static string Serialize(XElement root, bool canonical = false)
    {
        var text = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = false,
            ConformanceLevel = ConformanceLevel.Fragment,
            NewLineHandling = canonical ? NewLineHandling.None : NewLineHandling.Replace,
            NewLineChars = "\r\n",
            CheckCharacters = false,
        };
        using (var writer = XmlWriter.Create(text, settings))
            WriteElement(writer, root, canonical);
        return text.ToString();
    }

    private static void WriteElement(XmlWriter writer, XElement element, bool canonical)
    {
        var prefix = element.GetPrefixOfNamespace(element.Name.Namespace);
        writer.WriteStartElement(prefix ?? "", element.Name.LocalName, element.Name.NamespaceName);
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                if (attribute.Name.LocalName == "xmlns" && attribute.Name.Namespace == XNamespace.None)
                    writer.WriteAttributeString("xmlns", attribute.Value);
                else
                    writer.WriteAttributeString("xmlns", attribute.Name.LocalName, null, attribute.Value);
            }
            else if (attribute.Name.Namespace == XNamespace.None)
            {
                writer.WriteAttributeString(attribute.Name.LocalName, attribute.Value);
            }
            else
            {
                writer.WriteAttributeString(element.GetPrefixOfNamespace(attribute.Name.Namespace), attribute.Name.LocalName,
                    attribute.Name.NamespaceName, attribute.Value);
            }
        }

        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XElement child:
                    WriteElement(writer, child, canonical);
                    break;
                case XCData:
                    node.WriteTo(writer);
                    break;
                case XText value:
                    WriteText(writer, value.Value);
                    break;
                default:
                    node.WriteTo(writer);
                    break;
            }
        }

        if (element.IsEmpty && !canonical)
            writer.WriteEndElement();
        else
            writer.WriteFullEndElement();
    }

    private static void WriteText(XmlWriter writer, string value)
    {
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\r')
                continue;
            if (i > start)
                writer.WriteString(value[start..i]);
            writer.WriteCharEntity('\r');
            if (i + 1 < value.Length && value[i + 1] == '\n')
            {
                writer.WriteCharEntity('\n');
                i++;
            }
            start = i + 1;
        }
        if (start < value.Length)
            writer.WriteString(value[start..]);
    }

    /// <summary>Removes whitespace-only text nodes whose parent has child elements.</summary>
    internal static void StripLayout(XElement root)
    {
        foreach (var text in LayoutNodes(root).ToList())
            text.Remove();
    }

    private static IEnumerable<XText> LayoutNodes(XElement root) => root.DescendantNodes().OfType<XText>()
        .Where(t => t is not XCData && t.Parent is { HasElements: true } && string.IsNullOrWhiteSpace(t.Value));
}
