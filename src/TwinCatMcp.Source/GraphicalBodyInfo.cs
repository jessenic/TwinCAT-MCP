using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>Size and identity of one FBD/LD network, so an agent can pick a network without reading the body.</summary>
/// <param name="Index">1-based position in the body.</param>
/// <param name="Id">The network's stored Id (e.g. "4L"); null when the network has none.</param>
/// <param name="Hash">The first 16 hex digits of the SHA-256 of the network's canonical form.</param>
/// <param name="Chars">Characters of the network's XML as stored.</param>
/// <param name="Title">The network title without its quotes; null when empty.</param>
public sealed record NwlNetworkSummary(int Index, string? Id, string Hash, int Chars, string? Title);

/// <summary>
/// The size and identity of a graphical body, returned by every code read (plan section 2, step 1).
/// </summary>
/// <param name="BodyHash">Hex SHA-256 of the canonical form (<see cref="GraphicalXml.Canonical"/>): layout, field order and line ends do not change it.</param>
/// <param name="BodyChars">Characters of the body as stored.</param>
/// <param name="MinifiedChars">Characters with minifyGraphicalXml=true; null when the body cannot be minified safely.</param>
/// <param name="NetworkCount">FBD/LD: the number of networks; null for CFC and SFC.</param>
/// <param name="Networks">FBD/LD: one entry per network.</param>
public sealed record GraphicalBodyInfo(string BodyHash, int BodyChars, int? MinifiedChars, int? NetworkCount, IReadOnlyList<NwlNetworkSummary>? Networks)
{
    /// <summary>The info of a graphical body; null for ST or for text that is not a well-formed graphical body.</summary>
    public static GraphicalBodyInfo? Of(string? body)
    {
        if (GraphicalBody.RootTagOf(body) is null)
            return null;
        XElement root;
        try
        {
            root = GraphicalXml.Parse(body!);
        }
        catch (XmlException)
        {
            return null;
        }
        if (!GraphicalBody.StorageFormats.Contains(root.Name.LocalName, StringComparer.Ordinal))
            return null;

        int? minified;
        try
        {
            minified = GraphicalXml.Minify(body!).Length;
        }
        catch (Exception ex) when (ex is InvalidOperationException or XmlException)
        {
            minified = null;
        }

        IReadOnlyList<NwlNetworkSummary>? networks = null;
        if (root.Name.LocalName == "NWL")
        {
            var list = root.Element("XmlArchive")?.Element("Data")?.Element("o")?
                .Elements("l2").FirstOrDefault(e => (string?)e.Attribute("n") == "NetworkList");
            networks = (list?.Elements("o") ?? []).Select((network, i) => Summarize(network, i + 1)).ToList();
        }

        return new GraphicalBodyInfo(PlcCodeComparison.Sha256(GraphicalBody.Canonical(root)), body!.Length, minified, networks?.Count, networks);
    }

    /// <summary>
    /// The hash of one network as <see cref="NwlNetworkSummary.Hash"/> gives it. The network is typed from the list's
    /// cet when it has no t of its own, so a network has the same hash in a body with either list typing.
    /// </summary>
    public static string NetworkHash(XElement network)
    {
        var copy = new XElement(network);
        if (copy.Attribute("t") is null && network.Parent?.Attribute("cet") is { } cet)
            copy.SetAttributeValue("t", cet.Value);
        return PlcCodeComparison.Sha256(GraphicalBody.Canonical(copy))[..16];
    }

    private static NwlNetworkSummary Summarize(XElement network, int index)
    {
        string? Field(string name) => network.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == name) is { } v
            ? string.Concat(v.Nodes().OfType<XText>().Select(t => t.Value))
            : null;

        var title = Field("Title");
        if (title is { Length: >= 2 } && title[0] == '"' && title[^1] == '"')
            title = title[1..^1];
        return new NwlNetworkSummary(index, Field("Id"), NetworkHash(network), GraphicalXml.Serialize(network).Length,
            string.IsNullOrEmpty(title) ? null : title);
    }
}
