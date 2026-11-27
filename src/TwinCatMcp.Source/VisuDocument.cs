using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>
/// A TwinCAT visualization (.TcVIS): its elements and their properties, read from and edited in the file.
///
/// The body is CODESYS's serialized object archive. Each element (GenericVisualElem) has an identifier, a type
/// (VisuFbElemButton, VisuFbLabel, ...) and a member list of { Id, Value } pairs; group elements hold child
/// elements in their "Elements" list. A member Id is the CRC-32 of the element function block's member path
/// (e.g. "m_StaticPosition.iX"), so known paths are named (<see cref="VisuPropertyNames"/>) and the rest are shown
/// by Id. Only scalar values are edited, keeping their type and suffix; everything else in the file is left
/// byte-for-byte as it was.
/// </summary>
public sealed class VisuDocument
{
    private readonly XDocument _document;
    private readonly bool _hasBom;
    private readonly bool _crlf;

    private VisuDocument(string path, XDocument document, bool hasBom, bool crlf)
    {
        FilePath = path;
        _document = document;
        _hasBom = hasBom;
        _crlf = crlf;
        var visu = document.Root?.Element("Visu") ?? throw new InvalidDataException($"'{path}' is not a TwinCAT visualization (no <Visu> element).");
        Name = (string?)visu.Attribute("Name") ?? Path.GetFileNameWithoutExtension(path);
        Guid = (string?)visu.Attribute("Id") ?? "";
        var list = visu.Descendants("l").FirstOrDefault(l => (string?)l.Attribute("n") == "VisualElementList");
        Elements = list is null ? [] : Walk(list, parent: null).ToList();
    }

    public string FilePath { get; }
    public string Name { get; }
    public string Guid { get; }

    /// <summary>All elements, grouped elements included (their <see cref="VisuElement.Parent"/> is the group).</summary>
    public IReadOnlyList<VisuElement> Elements { get; }

    public static VisuDocument Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        // The XML reader normalises CRLF to LF; remember the original line ending to write it back unchanged.
        var crlf = Array.IndexOf(bytes, (byte)'\r') >= 0;
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return new VisuDocument(path, XDocument.Load(reader, LoadOptions.PreserveWhitespace), bom, crlf);
    }

    /// <summary>Finds an element by identifier (e.g. "ResetStepperButton" or "GenElemInst_52") or numeric element id.</summary>
    public VisuElement FindElement(string identifierOrId)
    {
        var key = identifierOrId.Trim();
        var match = Elements.Where(e => string.Equals(e.Identifier, key, StringComparison.OrdinalIgnoreCase) || e.ElementId.ToString(CultureInfo.InvariantCulture) == key).ToList();
        return match.Count switch
        {
            1 => match[0],
            0 => throw new ArgumentException($"Visualization '{Name}' has no element '{identifierOrId}'. Elements: {string.Join(", ", Elements.Take(40).Select(e => e.Identifier))}{(Elements.Count > 40 ? ", ..." : "")}."),
            _ => throw new ArgumentException($"'{identifierOrId}' matches {match.Count} elements in '{Name}'."),
        };
    }

    /// <summary>Writes the document back with its original encoding, BOM and formatting.</summary>
    public void Save(string path)
    {
        var settings = new System.Xml.XmlWriterSettings
        {
            Encoding = new UTF8Encoding(_hasBom),
            Indent = false,
            NewLineHandling = _crlf ? System.Xml.NewLineHandling.Replace : System.Xml.NewLineHandling.None,
            NewLineChars = _crlf ? "\r\n" : "\n",
        };
        using var stream = new MemoryStream();
        using (var writer = System.Xml.XmlWriter.Create(stream, settings))
            _document.Save(writer);

        var bytes = stream.ToArray();
        // Sanity check before touching the file the IDE may load: the result must parse again.
        using (var check = new StreamReader(new MemoryStream(bytes), Encoding.UTF8))
            XDocument.Load(check);
        File.WriteAllBytes(path, bytes);
    }

    private static IEnumerable<VisuElement> Walk(XElement list, VisuElement? parent)
    {
        foreach (var o in list.Elements("o"))
        {
            if (!o.Elements("v").Any(v => (string?)v.Attribute("n") == "VisualElementTypeName"))
                continue;  // the empty entry that starts the list
            var element = new VisuElement(o, parent);
            yield return element;
            var children = o.Elements("l").FirstOrDefault(l => (string?)l.Attribute("n") == "Elements");
            if (children is not null)
                foreach (var child in Walk(children, element))
                    yield return child;
        }
    }
}

public sealed class VisuElement
{
    private readonly XElement _node;

    internal VisuElement(XElement node, VisuElement? parent)
    {
        _node = node;
        Parent = parent;
        Identifier = Text("VisualElementIdentifier") ?? "";
        TypeName = Text("VisualElementTypeName") ?? "";
        ElementName = Text("VisualElementName") ?? "";
        ElementId = int.TryParse(Raw("VisualElementId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : -1;
        Properties = (node.Elements("o").FirstOrDefault(o => (string?)o.Attribute("n") == "VisualElemMemberList")
                ?.Elements("l").FirstOrDefault()?.Elements("o") ?? [])
            .Select(m => new VisuProperty(m))
            .Where(p => p.IsValid)
            .ToList();
    }

    public string Identifier { get; }
    public string TypeName { get; }
    public string ElementName { get; }
    public int ElementId { get; }
    public VisuElement? Parent { get; }
    public IReadOnlyList<VisuProperty> Properties { get; }

    /// <summary>Finds a property by alias (Text, X, Variable, ...), member path (m_StaticPosition.iX) or Id ("#390574330" or "390574330").</summary>
    public VisuProperty FindProperty(string nameOrId)
    {
        var key = nameOrId.Trim().TrimStart('#');
        uint? id = uint.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) ? numeric
            : VisuPropertyNames.Resolve(key) is { } path ? VisuPropertyNames.IdOf(path) : null;
        return (id is null ? null : Properties.FirstOrDefault(p => p.Id == id))
            ?? throw new ArgumentException($"Element '{Identifier}' ({TypeName}) has no property '{nameOrId}'. Known here: " +
                string.Join(", ", Properties.Where(p => p.Name is not null).Select(p => VisuPropertyNames.AliasOf(p.Name!) ?? p.Name)) +
                "; others by Id (#n).");
    }

    /// <summary>The property with this Id, or null.</summary>
    public VisuProperty? Find(uint id) => Properties.FirstOrDefault(p => p.Id == id);

    /// <summary>The property with this member path, or null.</summary>
    public VisuProperty? FindPath(string path) => Find(VisuPropertyNames.IdOf(path));

    private string? Raw(string name) => _node.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == name)?.Value;

    private string? Text(string name) => Raw(name) is { } raw ? VisuProperty.Unquote(raw) : null;
}

/// <summary>An element's font: size in pixels, style as System.Drawing flags (1 bold, 2 italic, 4 underline, 8 strikeout).</summary>
public sealed record VisuFont(string Name, float Size, int Style, uint? Argb, string? StyleColor);

public sealed class VisuProperty
{
    private readonly XElement? _value;

    internal VisuProperty(XElement member)
    {
        var idText = member.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == "Id")?.Value.TrimEnd('L', 'l');
        IsValid = uint.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
        Id = id;
        Name = VisuPropertyNames.NameOf(id);
        _value = member.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == "Value");
    }

    internal bool IsValid { get; }
    public uint Id { get; }

    /// <summary>The element function block's member path, when known.</summary>
    public string? Name { get; }

    public string? Alias => Name is null ? null : VisuPropertyNames.AliasOf(Name);

    /// <summary>Scalar values (text, numbers, booleans) can be edited; lists such as style colors are read-only.</summary>
    public bool IsEditable => _value is { Name.LocalName: "v" };

    public bool IsText => _value is { Name.LocalName: "v" } v && v.Value.StartsWith('"');

    /// <summary>The value for display: text unquoted, numbers without their U/L suffix, colors as ARGB hex.</summary>
    public string? Value => _value switch
    {
        null => null,
        { Name.LocalName: "n" } => null,
        { Name.LocalName: "v" } v => Display(v),
        { Name.LocalName: "l" } l when ((string?)l.Attribute("cet"))?.Contains("Color", StringComparison.Ordinal) == true
            => string.Join(", ", l.Elements("o").Select(c => ColorText(c))),
        { Name.LocalName: "o" } o when ((string?)o.Attribute("t"))?.Contains("Color", StringComparison.Ordinal) == true => ColorText(o),
        var other => $"({(string?)other.Attribute("t") ?? other.Name.LocalName})",
    };

    /// <summary>The element's font when this property is its font description (name, pixel size, style, color).</summary>
    public VisuFont? Font
    {
        get
        {
            // FontDescription (a font set on the element) and NamedStyleFont (a style font) share their layout.
            if (_value is not { Name.LocalName: "l" } l || (string?)l.Attribute("cet") is not ("FontDescription" or "NamedStyleFont") || l.Element("o") is not { } o)
                return null;
            string? V(XElement e, string n) => e.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == n)?.Value;
            var size = double.TryParse(V(o, "DoubleFontSize"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d
                : double.TryParse(V(o, "FontSize"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 12;
            var named = o.Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == "NamedColor");
            // A style color, when set, wins over the explicit color (labels on dark backgrounds use "White").
            var color = (named is null ? null : V(named, "Color")) ?? V(o, "ExplicitColor");
            return new VisuFont(
                Unquote(V(o, "FontName") ?? "\"Arial\""),
                (float)size,
                int.TryParse(V(o, "FontStyle"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var style) ? style : 0,
                long.TryParse(color, NumberStyles.Integer, CultureInfo.InvariantCulture, out var argb) ? (uint)argb : null,
                named is null ? null : Unquote(V(named, "CanonicalName") ?? ""));
        }
    }

    /// <summary>The raw scalar value: text unquoted, numbers without suffix; null for lists and objects.</summary>
    internal string? Scalar => _value is { Name.LocalName: "v" } v ? Display(v) : null;

    /// <summary>The color as ARGB: a plain DWORD value, a style color object, or the first color of a style color list.</summary>
    public uint? Argb
    {
        get
        {
            var color = _value switch
            {
                { Name.LocalName: "v" } v => v.Value.TrimEnd('U', 'L'),
                { Name.LocalName: "o" } o => o.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == "Color")?.Value,
                { Name.LocalName: "l" } l => l.Elements("o").FirstOrDefault()?.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == "Color")?.Value,
                _ => null,
            };
            return long.TryParse(color, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? (uint)n : null;
        }
    }

    /// <summary>True when the value looks like a PLC variable or expression (dotted path, operators), not plain text.</summary>
    public bool LooksLikeVariable
    {
        get
        {
            if (!IsText || Value is not { Length: > 0 } text || text.StartsWith('<'))
                return false;
            var isPath = text.Contains('.') || text.Contains('[') || text.StartsWith("NOT ", StringComparison.Ordinal);
            var onlyIdentifierChars = text.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '[' or ']' or ' ' or '(' or ')' or ',' or '^');
            return isPath && onlyIdentifierChars;
        }
    }

    /// <summary>Sets a scalar value, keeping its kind: text stays quoted, numbers keep their type and U/L suffix.</summary>
    public void SetValue(string value)
    {
        if (_value is not { Name.LocalName: "v" } v)
            throw new InvalidOperationException($"Property #{Id}{(Name is null ? "" : $" ({Name})")} is not a plain value ({Value}); it can't be edited.");

        var raw = v.Value;
        if (raw.StartsWith('"'))
        {
            v.Value = "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            return;
        }

        if (raw is "true" or "false")
        {
            v.Value = bool.TryParse(value, out var b) ? (b ? "true" : "false") : throw new ArgumentException($"#{Id} is a boolean; use true or false.");
            return;
        }

        var suffix = raw.Length > 0 && char.IsLetter(raw[^1]) ? raw[^1].ToString() : "";
        var number = value.Trim();
        if (number.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(number[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            number = hex.ToString(CultureInfo.InvariantCulture);
        var valid = suffix switch
        {
            "U" => uint.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            "L" => long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            _ when (string?)v.Attribute("t") is "Double" or "Single" => double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            _ when (string?)v.Attribute("t") is "Int16" => short.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            _ when (string?)v.Attribute("t") is "UInt16" => ushort.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            _ => long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        };
        if (!valid)
            throw new ArgumentException($"#{Id}{(Name is null ? "" : $" ({Name})")} holds {raw}; '{value}' is not a value of that kind.");
        v.Value = number + suffix;
    }

    internal static string Unquote(string raw)
        => raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' ? raw[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : raw;

    private static string Display(XElement v)
    {
        var raw = v.Value;
        if (raw.StartsWith('"'))
            return Unquote(raw);
        if (raw.Length > 1 && raw[^1] is 'U' or 'L' && char.IsDigit(raw[^2]))
            return raw[..^1];
        return raw;
    }

    private static string ColorText(XElement color)
    {
        var argb = color.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == "Color")?.Value;
        var style = color.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == "CanonicalName")?.Value;
        var hex = long.TryParse(argb, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? $"#{(uint)n:X8}" : argb ?? "?";
        return style is null ? hex : $"{hex} ({Unquote(style)})";
    }
}
