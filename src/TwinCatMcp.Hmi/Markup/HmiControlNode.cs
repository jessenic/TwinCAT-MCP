using System.Globalization;

namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// An element of a page: normally a control (<c>&lt;div id=".." data-tchmi-type=".."&gt;</c>). Plain elements without
/// a type are kept too, so that the tree has no holes, but they are not in <see cref="HmiMarkupDocument.Controls"/>.
/// Script blocks that carry an attribute value are folded into <see cref="Attributes"/> rather than being children.
/// </summary>
public sealed class HmiControlNode
{
    private readonly List<HmiControlNode> _children = [];
    private readonly List<HmiAttribute> _attributes = [];

    internal HmiControlNode(string tagName, HmiControlNode? parent, HmiTextSpan startTagSpan, int line)
    {
        TagName = tagName;
        Parent = parent;
        StartTagSpan = startTagSpan;
        Line = line;
        Depth = parent is null ? 0 : parent.Depth + 1;
    }

    /// <summary>"div" for every control; kept because the tokenizer accepts any element.</summary>
    public string TagName { get; }

    public string? Id => GetValue("id");

    /// <summary>The full type, e.g. "TcHmi.Controls.Beckhoff.TcHmiButton"; null for a plain element.</summary>
    public string? Type => GetValue(HmiAttributeNames.Type);

    /// <summary>"TcHmiButton" for "TcHmi.Controls.Beckhoff.TcHmiButton"; other types (a project's own) are returned whole.</summary>
    public string? ShortType => Type is { } type ? ShortenType(type) : null;

    public bool IsControl => Type is not null;

    public HmiControlNode? Parent { get; }

    /// <summary>Child elements in document order.</summary>
    public IReadOnlyList<HmiControlNode> Children => _children;

    /// <summary>0 for a top-level element (the view, content or user control itself).</summary>
    public int Depth { get; }

    /// <summary>From '&lt;' of the start tag to the '&gt;' of the end tag (or the end of the file when unclosed).</summary>
    public HmiTextSpan Span { get; internal set; }

    public HmiTextSpan StartTagSpan { get; }

    /// <summary>Null for a self-closing, void or unclosed element.</summary>
    public HmiTextSpan? EndTagSpan { get; internal set; }

    /// <summary>Between the start tag and the end tag: where children and script blocks live (empty when there is no end tag).</summary>
    public HmiTextSpan ContentSpan => EndTagSpan is { } end ? HmiTextSpan.FromBounds(StartTagSpan.End, end.Start) : new(StartTagSpan.End, 0);

    /// <summary>1-based line of the start tag.</summary>
    public int Line { get; }

    /// <summary>Inline attributes in source order, then script-block attributes in source order.</summary>
    public IReadOnlyList<HmiAttribute> Attributes => _attributes;

    /// <summary>
    /// Looks an attribute up by its full name ("data-tchmi-text"), short name ("text") or property name ("Text"),
    /// ignoring case. Returns the first match. A plain HTML attribute ("class", "style") is found by its literal
    /// name when no data-tchmi attribute matches.
    /// <para>
    /// Last, names are compared without their dashes: a user control host writes its parameters lower-cased but not
    /// kebab-cased (parameter "TextFontSize" is <c>data-tchmi-textfontsize</c>), and framework attributes such as
    /// <c>data-tchmi-zindex</c> are not the kebab form of their property name ("ZIndex") either.
    /// </para>
    /// </summary>
    public HmiAttribute? GetAttribute(string name)
    {
        var full = HmiAttributeNames.ToAttributeName(name);
        return _attributes.FirstOrDefault(a => string.Equals(a.Name, full, StringComparison.OrdinalIgnoreCase))
               ?? _attributes.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? FindWithoutDashes(full);
    }

    private HmiAttribute? FindWithoutDashes(string fullName)
    {
        if (!fullName.StartsWith(HmiAttributeNames.Prefix, StringComparison.Ordinal))
            return null;
        var key = fullName[HmiAttributeNames.Prefix.Length..].Replace("-", "", StringComparison.Ordinal);
        return _attributes.FirstOrDefault(a => a.Name.StartsWith(HmiAttributeNames.Prefix, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Name[HmiAttributeNames.Prefix.Length..].Replace("-", "", StringComparison.Ordinal), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The decoded value of <see cref="GetAttribute"/>, or null when the attribute is not set.</summary>
    public string? GetValue(string name) => GetAttribute(name)?.Value;

    public HmiLength? Left => GetLength("left");
    public HmiLength? Top => GetLength("top");
    public HmiLength? Right => GetLength("right");
    public HmiLength? Bottom => GetLength("bottom");
    public HmiLength? Width => GetLength("width");
    public HmiLength? Height => GetLength("height");

    /// <summary>"Value" (default), "Content" or "Parent": with Content or Parent the width value is ignored by the framework.</summary>
    public string? WidthMode => GetValue("width-mode");
    public string? HeightMode => GetValue("height-mode");

    /// <summary>The TcHmiGrid cell this control sits in, when its parent is a grid.</summary>
    public int? GridRow => GetInt("grid-row-index");
    public int? GridColumn => GetInt("grid-column-index");

    /// <summary>
    /// A position or size with its unit attribute ("data-tchmi-left" with "data-tchmi-left-unit"); the unit defaults
    /// to px as in the framework. Null when the value attribute is absent.
    /// </summary>
    public HmiLength? GetLength(string name)
    {
        var raw = GetValue(name);
        if (raw is null)
            return null;
        var unit = GetValue(name + "-unit");
        return HmiLength.Parse(raw, string.IsNullOrEmpty(unit) ? "px" : unit);
    }

    /// <summary>All descendants in document order (not including this node).</summary>
    public IEnumerable<HmiControlNode> Descendants()
    {
        foreach (var child in _children)
        {
            yield return child;
            foreach (var descendant in child.Descendants())
                yield return descendant;
        }
    }

    public override string ToString() => $"{Id ?? "<" + TagName + ">"} {ShortType}".TrimEnd();

    internal void AddChild(HmiControlNode child) => _children.Add(child);

    internal void AddAttribute(HmiAttribute attribute) => _attributes.Add(attribute);

    /// <summary>Script blocks come after the start tag but belong with the attributes; keep inline ones first.</summary>
    internal void SortAttributes() => _attributes.Sort((a, b) => (a.IsScriptBlock, b.IsScriptBlock) switch
    {
        (false, true) => -1,
        (true, false) => 1,
        _ => a.Span.Start.CompareTo(b.Span.Start),
    });

    internal static string ShortenType(string type)
    {
        // TcHmi.Controls.<Package>.<Control>: the package segment adds nothing in an outline.
        const string controls = "TcHmi.Controls.";
        if (type.StartsWith(controls, StringComparison.Ordinal))
        {
            var rest = type[controls.Length..];
            var dot = rest.IndexOf('.');
            if (dot > 0 && dot < rest.Length - 1)
                return rest[(dot + 1)..];
        }
        return type;
    }

    private int? GetInt(string name)
        => int.TryParse(GetValue(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>
/// A length attribute: <see cref="Value"/> is null when the text is not a number (typically a binding such as
/// "%s%PLC1.X%/s%"), in which case <see cref="Raw"/> carries the text.
/// </summary>
public sealed record HmiLength(string Raw, double? Value, string Unit)
{
    public static HmiLength Parse(string raw, string unit)
        => new(raw, double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null, unit);

    public bool IsPixels => Unit == "px";

    /// <summary>"120" for 120 px, "100%" for 100 %, the raw text for a non-numeric value.</summary>
    public override string ToString()
        => Value is { } value ? value.ToString("0.###", CultureInfo.InvariantCulture) + (IsPixels ? "" : Unit) : Raw;
}
