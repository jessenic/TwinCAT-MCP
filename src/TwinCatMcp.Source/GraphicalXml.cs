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

    /// <summary>The body without layout whitespace: typically 40 to 50 % of the pretty-printed size.</summary>
    public static string Minify(string xml)
    {
        var root = Parse(xml);
        StripLayout(root);
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>True when the body has no layout whitespace at all (a minified body).</summary>
    public static bool IsMinified(XElement root) => !LayoutNodes(root).Any();

    /// <summary>
    /// The text to hand to XAE. XAE stores a body that has layout whitespace verbatim, but re-indents one that has
    /// none and in doing so turns every empty leaf value into a whitespace value (measured on 3.1.4024.78 and
    /// 3.1.4026.27: an operator box's empty output name became "\r\n   "). A minified body therefore gets one line
    /// break between elements, which XAE stores as written; empty leaves stay empty. Other bodies pass unchanged.
    /// </summary>
    public static string PrepareForWrite(string xml)
    {
        var root = Parse(xml);
        if (!IsMinified(root))
            return xml;

        foreach (var parent in root.DescendantsAndSelf().Where(e => e.HasElements).ToList())
        {
            // Mixed content (text beside elements) is not layout; leave such an element alone.
            if (parent.Nodes().OfType<XText>().Any())
                continue;
            foreach (var child in parent.Elements().ToList())
                child.AddBeforeSelf(new XText("\r\n"));
            parent.Add(new XText("\r\n"));
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Canonical text of a body for comparison: no layout whitespace, line ends inside values as LF. Two bodies
    /// with the same canonical text are the same model; XAE's re-indentation does not change it, a changed, added
    /// or removed value does.
    /// </summary>
    public static string Canonical(string xml)
    {
        var root = Parse(xml);
        StripLayout(root);
        foreach (var text in root.DescendantNodes().OfType<XText>())
        {
            if (text.Value.Contains('\r'))
                text.Value = text.Value.Replace("\r\n", "\n").Replace('\r', '\n');
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Whether two graphical bodies are the same model; false when either is not well-formed XML.</summary>
    public static bool SameModel(string left, string right)
    {
        try { return string.Equals(Canonical(left), Canonical(right), StringComparison.Ordinal); }
        catch (XmlException) { return false; }
    }

    private static void StripLayout(XElement root)
    {
        foreach (var text in LayoutNodes(root).ToList())
            text.Remove();
    }

    private static IEnumerable<XText> LayoutNodes(XElement root) => root.DescendantNodes().OfType<XText>()
        .Where(t => t is not XCData && t.Parent is { HasElements: true } && string.IsNullOrWhiteSpace(t.Value));
}
