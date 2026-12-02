using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>One object or member as stored in a TwinCAT PLC object file.</summary>
/// <param name="Id">The element's Id attribute (the object's GUID), or null when it has none.</param>
/// <param name="Implementation">ST text, or the XML of a graphical body; null when the element has no body.</param>
/// <param name="ImplementationLanguage">The body's element name: ST, NWL, SFC, CFC ...</param>
public sealed record PlcFileMember(string? Id, string? Declaration, string? Implementation, string? ImplementationLanguage);

/// <summary>
/// Reads one object, or one of its members, from a .TcPOU/.TcGVL/.TcDUT/.TcIO file on disk. A POU file holds the
/// POU and all its actions, methods, properties (with Get/Set) and transitions, each as an element with Name and
/// Id. This is what tells whether text written through the IDE has reached the file.
/// </summary>
public static class PlcObjectFile
{
    /// <summary>
    /// Finds the element addressed by <paramref name="names"/>: the object's own name first, then member names
    /// (for a property accessor: POU, property, Get). Null when the file or the element does not exist.
    /// </summary>
    public static PlcFileMember? Find(string filePath, IReadOnlyList<string> names)
    {
        if (names.Count == 0 || !File.Exists(filePath))
            return null;

        XDocument document;
        try { document = LoadShared(filePath); }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException) { return null; }
        return Find(document, names);
    }

    /// <summary>The same lookup on file content.</summary>
    public static PlcFileMember? FindInText(string fileXml, IReadOnlyList<string> names)
        => names.Count == 0 ? null : Find(XDocument.Parse(fileXml, LoadOptions.PreserveWhitespace), names);

    private static PlcFileMember? Find(XDocument document, IReadOnlyList<string> names)
    {
        var element = document.Root;
        foreach (var name in names)
        {
            element = element?.Elements().FirstOrDefault(e =>
                string.Equals((string?)e.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
            if (element is null)
                return null;
        }

        var body = element!.Element("Implementation")?.Elements().FirstOrDefault();
        var language = body?.Name.LocalName;
        string? implementation = body is null ? null
            : language!.Equals("ST", StringComparison.OrdinalIgnoreCase) ? body.Value
            : body.ToString(SaveOptions.DisableFormatting);
        return new PlcFileMember((string?)element.Attribute("Id"), element.Element("Declaration")?.Value, implementation, language);
    }

    // XAE may be writing the file at this moment; read it shared and give a writer a moment to finish.
    private static XDocument LoadShared(string filePath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            }
            catch (Exception ex) when (ex is IOException or XmlException && attempt < 5)
            {
                Thread.Sleep(150);
            }
        }
    }
}
