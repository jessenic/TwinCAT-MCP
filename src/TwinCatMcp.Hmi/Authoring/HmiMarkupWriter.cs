using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>An edit operation could not be applied; nothing was written. The message says what to change.</summary>
public sealed class HmiEditException(string message) : Exception(message);

/// <summary>
/// Writes markup the way the TE2000 designer does, so new and changed controls look like the rest of the page:
/// <list type="bullet">
/// <item><c>&lt;div id=".." data-tchmi-type=".." …&gt;</c> with the other attributes sorted by name (the designer's
/// order for a new control), values with <c>"</c> and <c>&amp;</c> escaped as entities;</item>
/// <item>object and array values as <c>&lt;script data-tchmi-target-attribute=".." type="application/json"&gt;</c>
/// blocks with the JSON on its own lines, indented by two spaces; the trigger block starts its JSON right after the
/// tag (<c>&gt;[</c> … <c>]&lt;/script&gt;</c>);</item>
/// <item>a blank line between sibling controls and before a parent's end tag; the file's own line endings.</item>
/// </list>
/// </summary>
public static class HmiMarkupWriter
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Escapes an inline attribute value for a double-quoted attribute.</summary>
    public static string EscapeAttribute(string value, char quote = '"')
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '&': builder.Append("&amp;"); break;
                case '"' when quote != '\'': builder.Append("&quot;"); break;
                case '\'' when quote == '\'': builder.Append("&#39;"); break;
                default: builder.Append(c); break;
            }
        }
        return builder.ToString();
    }

    /// <summary>JSON as the designer formats it: two-space indent, the given line break, non-ASCII text kept.</summary>
    public static string FormatJson(JsonElement value, string newLine)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions with { NewLine = newLine }))
            value.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string FormatJson(string json, string newLine)
    {
        using var document = JsonDocument.Parse(json);
        return FormatJson(document.RootElement, newLine);
    }

    /// <summary>A script-block attribute element.</summary>
    public static string ScriptBlock(string attributeName, string formattedJson, string newLine)
        => attributeName.Equals(HmiAttributeNames.Trigger, StringComparison.OrdinalIgnoreCase)
            ? $"<script data-tchmi-target-attribute=\"{attributeName}\" type=\"application/json\">{formattedJson}</script>"
            : $"<script data-tchmi-target-attribute=\"{attributeName}\" type=\"application/json\">{newLine}{formattedJson}{newLine}</script>";

    /// <summary>A whole new control element.</summary>
    /// <param name="inline">Inline attributes other than id and type; written sorted by name.</param>
    /// <param name="scripts">Script-block attributes (name, formatted JSON) in the given order.</param>
    public static string Control(string id, string type, IEnumerable<KeyValuePair<string, string>> inline,
        IEnumerable<KeyValuePair<string, string>> scripts, string newLine)
    {
        var builder = new StringBuilder();
        builder.Append("<div id=\"").Append(EscapeAttribute(id)).Append("\" data-tchmi-type=\"").Append(EscapeAttribute(type)).Append('"');
        foreach (var (name, value) in inline.OrderBy(p => p.Key, StringComparer.Ordinal))
            builder.Append(' ').Append(name).Append("=\"").Append(EscapeAttribute(value)).Append('"');
        builder.Append('>').Append(newLine);
        foreach (var (name, json) in scripts)
            builder.Append(ScriptBlock(name, json, newLine)).Append(newLine);
        builder.Append(newLine).Append("</div>");
        return builder.ToString();
    }
}
