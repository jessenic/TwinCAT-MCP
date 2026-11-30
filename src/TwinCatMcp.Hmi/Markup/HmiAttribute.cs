namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// One attribute of a control, written either inline in the start tag (<c>data-tchmi-text="Start"</c>) or, for
/// object and array values, as a child <c>&lt;script data-tchmi-target-attribute="data-tchmi-x" type="application/json"&gt;</c>
/// block. Both are the same thing to the framework, so they are one list here; <see cref="IsScriptBlock"/> tells
/// them apart for editing.
/// </summary>
public sealed class HmiAttribute
{
    internal HmiAttribute(string name, string value, string rawValue, bool isScriptBlock, bool hasValue, char quote,
        HmiTextSpan span, HmiTextSpan nameSpan, HmiTextSpan valueSpan, int line)
    {
        Name = name;
        Value = value;
        RawValue = rawValue;
        IsScriptBlock = isScriptBlock;
        HasValue = hasValue;
        Quote = quote;
        Span = span;
        NameSpan = nameSpan;
        ValueSpan = valueSpan;
        Line = line;
    }

    /// <summary>The attribute name as written, normally the full "data-tchmi-..." name (or "id").</summary>
    public string Name { get; }

    /// <summary>"text-font-size" for "data-tchmi-text-font-size".</summary>
    public string ShortName => HmiAttributeNames.ToShortName(Name);

    /// <summary>"TextFontSize" for "data-tchmi-text-font-size", the name Description.json uses.</summary>
    public string PropertyName => HmiAttributeNames.ToPropertyName(Name);

    /// <summary>
    /// The value: HTML entities decoded for an inline attribute (&amp;quot; -> "), the JSON text as written for a
    /// script block (script content is raw text in HTML, so it is never entity-decoded).
    /// </summary>
    public string Value { get; }

    /// <summary>The value exactly as it is in the source (entities not decoded), i.e. the text under <see cref="ValueSpan"/>.</summary>
    public string RawValue { get; }

    public bool IsScriptBlock { get; }

    /// <summary>False for a bare attribute without "=value" (valid HTML, never written by the designer).</summary>
    public bool HasValue { get; }

    /// <summary>The quote character of an inline value: '"', '\'' or '\0' when unquoted or a script block.</summary>
    public char Quote { get; }

    /// <summary>The whole attribute: <c>name="value"</c> inline, or the whole &lt;script&gt;...&lt;/script&gt; element.</summary>
    public HmiTextSpan Span { get; }

    /// <summary>The attribute name inline; the target-attribute value for a script block.</summary>
    public HmiTextSpan NameSpan { get; }

    /// <summary>The value between the quotes, or the JSON between &lt;script ...&gt; and &lt;/script&gt;.</summary>
    public HmiTextSpan ValueSpan { get; }

    /// <summary>1-based line of the attribute's start.</summary>
    public int Line { get; }

    public override string ToString() => IsScriptBlock ? $"{Name} (script block)" : $"{Name}=\"{Value}\"";
}
