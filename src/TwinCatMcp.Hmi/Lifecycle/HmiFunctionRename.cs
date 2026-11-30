using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>A file text rewritten for a function rename, and how many places changed.</summary>
public sealed record HmiTextRewrite(string Text, int Rewritten);

/// <summary>
/// The text side of renaming a project function ("Functions/Format.ts" to "Functions/FormatSpeed.ts"): the function
/// takes the new file name as its name, so its description, its code and every page call change with it.
/// <list type="bullet">
/// <item>.function.json: <c>function.name</c> and the dependency file entry that names the compiled script.</item>
/// <item>.ts/.js: the qualified name (<c>TcHmi.Functions.HMI.Format</c>), the bare name as a whole identifier
/// (<c>export function Format</c>) and as a string (<c>registerFunctionEx('Format', …)</c>).</item>
/// <item>Pages: the qualified name as a whole identifier in any attribute: %f% calls, Function actions'
/// <c>fn</c>, JavaScript actions.</item>
/// </list>
/// Every edit is a span edit; the rest of each file stays byte for byte as it was.
/// </summary>
public static class HmiFunctionRename
{
    /// <summary>Rewrites the page's calls of <paramref name="oldQualified"/> to <paramref name="newQualified"/>.</summary>
    public static HmiReferenceRewrite RewriteReferences(string text, string oldQualified, string newQualified)
    {
        if (!text.Contains(oldQualified, StringComparison.Ordinal))
            return new HmiReferenceRewrite(text, 0, []);
        var document = HmiMarkupDocument.Parse(text);
        var pattern = HmiItemLifecycle.FunctionNamePattern(oldQualified);
        var edits = new List<HmiTextEdit>();
        var places = new List<string>();
        foreach (var control in document.Controls)
        {
            foreach (var attribute in control.Attributes)
            {
                if (!attribute.HasValue || attribute.Name is "id" || attribute.Name.Equals(HmiAttributeNames.Type, StringComparison.OrdinalIgnoreCase))
                    continue;
                var found = 0;
                foreach (Match match in pattern.Matches(attribute.RawValue))
                {
                    edits.Add(new HmiTextEdit(new HmiTextSpan(attribute.ValueSpan.Start + match.Index, match.Length), newQualified));
                    found++;
                }
                if (found > 0)
                    places.Add($"{control.Id ?? control.TagName} {attribute.Name}{(found > 1 ? $" ({found}x)" : "")}");
            }
        }
        return edits.Count == 0 ? new HmiReferenceRewrite(text, 0, []) : new HmiReferenceRewrite(HmiTextEdit.Apply(text, edits), edits.Count, places);
    }

    /// <summary>
    /// The .function.json with <c>function.name</c> set to <paramref name="newName"/> and every string that names the
    /// old compiled script (<c>"Format.js"</c>, also with a folder) renamed to the new one.
    /// </summary>
    public static HmiTextRewrite RewriteDescription(string json, string oldName, string newName, string oldStem, string newStem)
    {
        // The current shape nests the function under "function"; an older flat file has its name at the root.
        bool nested;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            nested = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return new HmiTextRewrite(json, 0); }
        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var edits = new List<HmiTextEdit>();
        var path = new List<string?>();
        string? property = null;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    path.Add(property);
                    property = null;
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    path.RemoveAt(path.Count - 1);
                    property = null;
                    break;
                case JsonTokenType.PropertyName:
                    property = reader.GetString();
                    break;
                case JsonTokenType.String:
                    var value = reader.GetString();
                    string? replacement = null;
                    // { "function": { "name": "Format" } }: path is [null (root), "function"].
                    if (property == "name" && value == oldName && (nested ? path.Count == 2 && path[1] == "function" : path.Count == 1))
                        replacement = newName;
                    else if (value is not null && NamesScript(value, oldStem) is { } prefix)
                        replacement = prefix + newStem + ".js";
                    if (replacement is not null && !reader.ValueIsEscaped)
                    {
                        // TokenStartIndex is the opening quote; the value follows it.
                        var start = Encoding.UTF8.GetCharCount(bytes, 0, (int)reader.TokenStartIndex + 1);
                        var length = Encoding.UTF8.GetCharCount(reader.ValueSpan);
                        edits.Add(new HmiTextEdit(new HmiTextSpan(start, length), replacement));
                    }
                    property = null;
                    break;
                default:
                    property = null;
                    break;
            }
        }
        return new HmiTextRewrite(edits.Count == 0 ? json : HmiTextEdit.Apply(json, edits), edits.Count);
    }

    /// <summary>"Functions/" for "Functions/Format.js" (stem "Format"), "" for "Format.js"; null when the value names another file.</summary>
    private static string? NamesScript(string value, string oldStem)
    {
        var name = value[(value.LastIndexOf('/') + 1)..];
        return name.Equals(oldStem + ".js", StringComparison.OrdinalIgnoreCase) ? value[..^name.Length] : null;
    }

    /// <summary>
    /// The function's code with its name changed: the qualified name, and the bare name as a whole identifier or
    /// string (not after a '.', so <c>value.Format</c> of another object stays).
    /// </summary>
    public static HmiTextRewrite RewriteScript(string code, string oldName, string newName, string? ns)
    {
        var count = 0;
        var text = code;
        if (ns is { Length: > 0 })
        {
            var qualified = HmiItemLifecycle.FunctionNamePattern(ns + "." + oldName);
            text = qualified.Replace(text, _ => { count++; return ns + "." + newName; });
        }
        var bare = new Regex($@"(?<![\w$.]){Regex.Escape(oldName)}(?![\w$])", RegexOptions.CultureInvariant);
        text = bare.Replace(text, _ => { count++; return newName; });
        return new HmiTextRewrite(text, count);
    }

    /// <summary>True when <paramref name="name"/> can be a function name (a JavaScript identifier).</summary>
    public static bool IsFunctionName(string name) => Regex.IsMatch(name, @"^[A-Za-z_$][A-Za-z0-9_$]*$");
}
