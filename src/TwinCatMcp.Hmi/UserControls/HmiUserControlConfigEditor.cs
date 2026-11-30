using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Scripts;

namespace TwinCatMcp.Hmi.UserControls;

/// <summary>One parameter of a user control (an entry of its .usercontrol.json "parameters").</summary>
/// <param name="AttributeName">The host attribute ("data-tchmi-speed").</param>
/// <param name="DefaultValueJson">Raw JSON of defaultValue, or null when there is none.</param>
public sealed record HmiUserControlParameter(
    string AttributeName,
    string? PropertyName,
    string? DisplayName,
    string? Type,
    bool RequiredOnCompile,
    string? DefaultValueJson,
    bool ReadOnly = false)
{
    /// <summary>The name %pp% bindings and the agent use: propertyName, else displayName, else the attribute without its prefix.</summary>
    public string Name => PropertyName ?? DisplayName ?? AttributeName["data-tchmi-".Length..];
}

/// <summary>The outcome of <see cref="HmiUserControlConfigEditor.Apply"/>.</summary>
/// <param name="Removed">Parameters that were removed (hosts may still pass them).</param>
/// <param name="Retyped">Parameters whose type changed (hosts' literal values may no longer fit).</param>
public sealed record HmiParameterEditResult(
    string Text,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<HmiUserControlParameter> Before,
    IReadOnlyList<HmiUserControlParameter> After,
    IReadOnlyList<HmiUserControlParameter> Removed,
    IReadOnlyList<HmiUserControlParameter> Added,
    IReadOnlyList<HmiUserControlParameter> Retyped);

/// <summary>
/// Adds, changes and removes user control parameters in a .usercontrol.json as span edits: only the parameter
/// objects (and the members of them) an operation names are written; every other character stays as it was.
/// New parameters are written the way TE2000's user control editor writes them (checked against existing projects):
/// <c>name</c> "data-tchmi-" + the lower-case property name (no dashes: "TextFontSize" -> data-tchmi-textfontsize),
/// displayName, visible, type, category, description, [defaultValue], requiredOnCompile, readOnly, bindable, heritable,
/// propertyName, propertySetterName (set&lt;Name&gt;), propertyGetterName (get&lt;Name&gt;), refTo; two-space indent
/// and the file's own line breaks.
/// </summary>
public static partial class HmiUserControlConfigEditor
{
    public const string Prefix = "data-tchmi-";

    private static readonly JsonWriterOptions ValueOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Upsert fields and the .usercontrol.json member each one sets.</summary>
    private static readonly (string Field, string Member)[] Fields =
    [
        ("type", "type"), ("defaultValue", "defaultValue"), ("description", "description"), ("displayName", "displayName"),
        ("category", "category"), ("bindable", "bindable"), ("visible", "visible"), ("required", "requiredOnCompile"),
        ("readOnly", "readOnly"), ("themeable", "themeable"), ("heritable", "heritable"), ("defaultValueInternal", "defaultValueInternal"),
    ];

    public static string AttributeNameFor(string name) => Prefix + name.ToLowerInvariant();

    /// <summary>The parameters of a .usercontrol.json text, in file order.</summary>
    public static IReadOnlyList<HmiUserControlParameter> ReadParameters(string text)
    {
        using var document = JsonDocument.Parse(text, HmiJsonSchema.Options);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<HmiUserControlParameter>();
        foreach (var p in parameters.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object))
        {
            string? Str(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Str("name") is not { Length: > 0 } attribute)
                continue;
            result.Add(new HmiUserControlParameter(attribute, Str("propertyName"), Str("displayName"), Str("type"),
                p.TryGetProperty("requiredOnCompile", out var r) && r.ValueKind == JsonValueKind.True,
                p.TryGetProperty("defaultValue", out var d) && d.ValueKind != JsonValueKind.Null ? d.GetRawText() : null,
                p.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True));
        }
        return result;
    }

    /// <summary>Finds a parameter by property name, display name or attribute name (with or without dashes and prefix).</summary>
    public static HmiUserControlParameter? Find(IEnumerable<HmiUserControlParameter> parameters, string name)
    {
        var list = parameters.ToList();
        var key = name.Trim();
        static string Plain(string s) => s.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var attribute = key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? key : Prefix + key;
        return list.FirstOrDefault(p => string.Equals(p.PropertyName, key, StringComparison.Ordinal))
               ?? list.FirstOrDefault(p => string.Equals(p.PropertyName, key, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(p => string.Equals(p.AttributeName, attribute, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(p => Plain(p.AttributeName) == Plain(attribute))
               ?? list.FirstOrDefault(p => string.Equals(p.DisplayName, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Applies <paramref name="upsert"/> (objects {name, type?, defaultValue?, description?, displayName?, category?,
    /// bindable?, visible?, required?, readOnly?, themeable?, heritable?, attributeName?}) and <paramref name="remove"/>
    /// (names) to a .usercontrol.json text. Throws <see cref="HmiEditException"/> naming the problem.
    /// </summary>
    /// <param name="isHostAttribute">True for an attribute every host already has (data-tchmi-width …): a parameter must not take it.</param>
    public static HmiParameterEditResult Apply(string text, IReadOnlyList<JsonElement> upsert, IReadOnlyList<string> remove, Func<string, bool>? isHostAttribute = null)
    {
        if (upsert.Count == 0 && remove.Count == 0)
            throw new HmiEditException("Pass parameters to upsert and/or names to remove.");
        HmiJsonSpan root;
        try { root = HmiJsonSpan.Parse(text); }
        catch (JsonException ex) { throw new HmiEditException($"The .usercontrol.json is not valid JSON ({ex.Message}); fix it with write_hmi_file first."); }
        if (root.Kind != JsonValueKind.Object)
            throw new HmiEditException("The .usercontrol.json is not a JSON object.");
        var before = ReadParameters(text);
        var changes = new List<string>();
        var warnings = new List<string>();
        var nl = HmiFileText.NewLineOf(text);
        var current = text;
        var removed = new List<HmiUserControlParameter>();
        var added = new List<HmiUserControlParameter>();
        var retyped = new List<HmiUserControlParameter>();

        foreach (var name in remove)
        {
            var parameters = ReadParameters(current);
            var match = Find(parameters, name) ?? throw new HmiEditException(
                $"remove: no parameter '{name}'. Parameters: {string.Join(", ", parameters.Select(p => p.Name))}.");
            var spans = HmiJsonSpan.Parse(current)["parameters"]!;
            current = RemoveItem(current, spans, IndexOfAttribute(current, spans, match.AttributeName));
            removed.Add(match);
            changes.Add($"remove parameter {match.Name} ({match.AttributeName})");
        }

        var i = 0;
        foreach (var item in upsert)
        {
            var where = $"upsert[{i++}]";
            if (item.ValueKind != JsonValueKind.Object)
                throw new HmiEditException($"{where}: each entry is an object such as {{\"name\":\"Speed\",\"type\":\"Number\"}}.");
            var allowed = new HashSet<string>(Fields.Select(f => f.Field).Append("name").Append("attributeName"), StringComparer.Ordinal);
            var unknown = item.EnumerateObject().Select(p => p.Name).Where(n => !allowed.Contains(n)).ToList();
            if (unknown.Count > 0)
                throw new HmiEditException($"{where}: unknown field(s) {string.Join(", ", unknown)}; allowed: {string.Join(", ", allowed)}.");
            var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : throw new HmiEditException($"{where}: missing \"name\" (the parameter's property name, e.g. \"Speed\").");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var removals = new List<string>();
            foreach (var (field, member) in Fields)
            {
                if (!item.TryGetProperty(field, out var value))
                    continue;
                if (value.ValueKind == JsonValueKind.Null && field is "defaultValue" or "defaultValueInternal")
                {
                    removals.Add(member);
                    continue;
                }
                values[member] = field switch
                {
                    "type" => Quote(HmiScriptTemplates.NormalizeType(value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                                    ?? throw new HmiEditException($"{where}: \"type\" is required, e.g. \"Number\", \"String\", \"Boolean\" or a tchmi ref.")),
                    "description" or "displayName" or "category" or "themeable" when value.ValueKind != JsonValueKind.String
                        => throw new HmiEditException($"{where}: \"{field}\" must be a string."),
                    "bindable" or "visible" or "required" or "readOnly" or "heritable" when value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                        => throw new HmiEditException($"{where}: \"{field}\" must be true or false."),
                    _ => Raw(value, nl),
                };
            }

            var parameters = ReadParameters(current);
            var existing = Find(parameters, name);
            var attributeOverride = item.TryGetProperty("attributeName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString()!.Trim() : null;
            if (existing is not null)
            {
                if (attributeOverride is not null && !attributeOverride.Equals(existing.AttributeName, StringComparison.OrdinalIgnoreCase))
                    throw new HmiEditException($"{where}: '{existing.Name}' exists with attribute {existing.AttributeName}; renaming a parameter is a remove plus an add (and hosts must follow).");
                var spans = HmiJsonSpan.Parse(current)["parameters"]!;
                var itemIndex = IndexOfAttribute(current, spans, existing.AttributeName);
                current = UpdateItem(current, spans.Items[itemIndex], values, removals, nl);
                var after = ReadParameters(current).First(p => p.AttributeName == existing.AttributeName);
                if (!string.Equals(after.Type, existing.Type, StringComparison.Ordinal))
                    retyped.Add(after);
                var fields = values.Keys.Concat(removals.Select(r => r + "=(removed)")).ToList();
                changes.Add(fields.Count == 0 ? $"parameter {existing.Name} unchanged" : $"change parameter {existing.Name}: {string.Join(", ", fields)}");
                continue;
            }

            if (!IdentifierPattern().IsMatch(name))
                throw new HmiEditException($"{where}: '{name}' is not a usable parameter name: letters, digits and '_', starting with a letter or '_' (it becomes the property name and %pp%{name}%/pp%).");
            if (!values.ContainsKey("type"))
                throw new HmiEditException($"{where}: a new parameter needs \"type\" (e.g. \"String\", \"Number\", \"Boolean\", \"INT\" or a tchmi ref).");
            var attribute = attributeOverride ?? AttributeNameFor(name);
            if (!attribute.StartsWith(Prefix, StringComparison.Ordinal) || attribute.Length <= Prefix.Length || attribute.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '>' or '<' or '='))
                throw new HmiEditException($"{where}: attributeName '{attribute}' must be data-tchmi-<name> in lower case.");
            static string Plain(string s) => s.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
            if (parameters.FirstOrDefault(p => Plain(p.AttributeName) == Plain(attribute)) is { } clash)
                throw new HmiEditException($"{where}: attribute {attribute} collides with parameter {clash.Name} ({clash.AttributeName}).");
            if (isHostAttribute?.Invoke(attribute) == true)
                throw new HmiEditException($"{where}: {attribute} is already an attribute of every user control host (TcHmiUserControlHost); choose another name.");

            var parameterObject = NewParameter(name, attribute, values, nl);
            var spansNow = HmiJsonSpan.Parse(current);
            current = AppendItem(current, spansNow, parameterObject, nl);
            var created = ReadParameters(current).First(p => p.AttributeName == attribute);
            added.Add(created);
            changes.Add($"add parameter {name} ({attribute}, {Unquote(values["type"])})");
        }

        return new HmiParameterEditResult(current, changes, warnings, before, ReadParameters(current), removed, added, retyped);
    }

    // --- span edits ------------------------------------------------------------------------------------------------

    private static int IndexOfAttribute(string text, HmiJsonSpan parameters, string attribute)
    {
        for (var i = 0; i < parameters.Items.Count; i++)
            if (parameters.Items[i]["name"] is { Kind: JsonValueKind.String } name
                && string.Equals(JsonSerializer.Deserialize<string>(name.Text(text)), attribute, StringComparison.Ordinal))
                return i;
        throw new HmiEditException($"Parameter {attribute} not found in the file.");
    }

    /// <summary>Removes array item <paramref name="index"/> with its separating comma and line break.</summary>
    private static string RemoveItem(string text, HmiJsonSpan array, int index)
    {
        var items = array.Items;
        int start, end;
        if (items.Count == 1)
        {
            // The only item: leave an empty array as the template has it ("parameters": []).
            start = array.Start + 1;
            end = array.End - 1;
        }
        else if (index > 0)
        {
            start = items[index - 1].End;
            end = items[index].End;
        }
        else
        {
            start = items[0].Start;
            end = items[1].Start;
        }
        return text[..start] + text[end..];
    }

    /// <summary>Sets members of one parameter object: an existing member's value is replaced in place, a new one goes after the last member.</summary>
    private static string UpdateItem(string text, HmiJsonSpan item, Dictionary<string, string> values, List<string> removals, string nl)
    {
        var edits = new List<(int Start, int End, string Replacement)>();
        var memberIndent = MemberIndent(text, item);
        foreach (var (member, value) in values)
        {
            var existing = item.Properties.FirstOrDefault(p => p.Name == member);
            if (existing.Value is not null)
                edits.Add((existing.Value.Start, existing.Value.End, Reindent(value, LineIndent(text, existing.NameStart), nl)));
        }
        foreach (var member in removals)
        {
            var index = item.Properties.ToList().FindIndex(p => p.Name == member);
            if (index < 0)
                continue;
            var props = item.Properties;
            if (props.Count == 1)
                edits.Add((item.Start + 1, item.End - 1, ""));
            else if (index > 0)
                edits.Add((props[index - 1].Value.End, props[index].Value.End, ""));
            else
                edits.Add((props[0].NameStart, props[1].NameStart, ""));
        }
        var appended = values.Where(v => item.Properties.All(p => p.Name != v.Key)).ToList();
        if (appended.Count > 0)
        {
            var insertAt = item.Properties.Count > 0 ? item.Properties[^1].Value.End : item.Start + 1;
            var builder = new StringBuilder();
            foreach (var (member, value) in appended)
            {
                if (builder.Length > 0 || item.Properties.Count > 0)
                    builder.Append(',');
                builder.Append(nl).Append(memberIndent).Append(Quote(member)).Append(": ").Append(Reindent(value, memberIndent, nl));
            }
            edits.Add((insertAt, insertAt, builder.ToString()));
        }
        foreach (var (start, end, replacement) in edits.OrderByDescending(e => e.Start))
            text = text[..start] + replacement + text[end..];
        return text;
    }

    /// <summary>Appends an object to "parameters" (creating the member when the file has none).</summary>
    private static string AppendItem(string text, HmiJsonSpan root, string objectText, string nl)
    {
        var unit = IndentUnit(text, root);
        if (root["parameters"] is not { Kind: JsonValueKind.Array } array)
        {
            if (root["parameters"] is not null)
                throw new HmiEditException("\"parameters\" in the .usercontrol.json is not an array; fix it with write_hmi_file first.");
            var rootIndent = root.Properties.Count > 0 ? LineIndent(text, root.Properties[0].NameStart) : unit;
            var member = $"{Quote("parameters")}: [{nl}{Reindent(objectText, rootIndent + unit, nl, first: true)}{nl}{rootIndent}]";
            var at = root.Properties.Count > 0 ? root.Properties[^1].Value.End : root.Start + 1;
            return text[..at] + (root.Properties.Count > 0 ? "," : "") + nl + rootIndent + member + (root.Properties.Count > 0 ? "" : nl) + text[at..];
        }
        var keyIndent = LineIndent(text, root.Properties.First(p => p.Name == "parameters").NameStart);
        if (array.Items.Count == 0)
        {
            var itemIndent = keyIndent + unit;
            return text[..array.Start] + "[" + nl + Reindent(objectText, itemIndent, nl, first: true) + nl + keyIndent + "]" + text[array.End..];
        }
        var indent = LineIndent(text, array.Items[^1].Start);
        var last = array.Items[^1].End;
        return text[..last] + "," + nl + Reindent(objectText, indent, nl, first: true) + text[last..];
    }

    /// <summary>A new parameter object in the designer's member order, formatted with two-space indent from column 0.</summary>
    private static string NewParameter(string name, string attribute, Dictionary<string, string> values, string nl)
    {
        var members = new List<(string, string)>
        {
            ("name", Quote(attribute)),
            ("displayName", values.GetValueOrDefault("displayName") ?? Quote(name)),
            ("visible", values.GetValueOrDefault("visible") ?? "true"),
            ("type", values["type"]),
            ("category", values.GetValueOrDefault("category") ?? Quote("Common")),
            ("description", values.GetValueOrDefault("description") ?? Quote("")),
        };
        if (values.TryGetValue("defaultValue", out var defaultValue))
            members.Add(("defaultValue", defaultValue));
        if (values.TryGetValue("defaultValueInternal", out var internalDefault))
            members.Add(("defaultValueInternal", internalDefault));
        if (values.TryGetValue("themeable", out var themeable))
            members.Add(("themeable", themeable));
        members.Add(("requiredOnCompile", values.GetValueOrDefault("requiredOnCompile") ?? "false"));
        members.Add(("readOnly", values.GetValueOrDefault("readOnly") ?? "false"));
        members.Add(("bindable", values.GetValueOrDefault("bindable") ?? "true"));
        members.Add(("heritable", values.GetValueOrDefault("heritable") ?? "true"));
        var capitalized = char.ToUpperInvariant(name[0]) + name[1..];
        members.Add(("propertyName", Quote(name)));
        members.Add(("propertySetterName", Quote("set" + capitalized)));
        members.Add(("propertyGetterName", Quote("get" + capitalized)));
        members.Add(("refTo", Quote("")));
        var builder = new StringBuilder("{").Append(nl);
        for (var i = 0; i < members.Count; i++)
        {
            var (member, value) = members[i];
            builder.Append("  ").Append(Quote(member)).Append(": ").Append(Reindent(value, "  ", nl)).Append(i < members.Count - 1 ? "," : "").Append(nl);
        }
        return builder.Append('}').ToString();
    }

    // --- formatting ------------------------------------------------------------------------------------------------

    private static string Quote(string text)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ValueOptions))
            writer.WriteStringValue(text);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Unquote(string json) => JsonSerializer.Deserialize<string>(json) ?? json;

    /// <summary>A value as JSON text: objects and arrays indented by two spaces from column 0.</summary>
    private static string Raw(JsonElement value, string nl)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ValueOptions with { Indented = value.ValueKind is JsonValueKind.Object or JsonValueKind.Array, IndentSize = 2, NewLine = nl }))
            value.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Indents every line after the first of a multi-line value (or all lines with <paramref name="first"/>).</summary>
    private static string Reindent(string value, string indent, string nl, bool first = false)
    {
        var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var builder = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                builder.Append(nl);
            if (i > 0 || first)
                builder.Append(indent);
            builder.Append(lines[i]);
        }
        return builder.ToString();
    }

    private static string LineIndent(string text, int offset)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1;
        var end = lineStart;
        while (end < offset && text[end] is ' ' or '\t')
            end++;
        return text[lineStart..end];
    }

    private static string MemberIndent(string text, HmiJsonSpan item)
        => item.Properties.Count > 0 ? LineIndent(text, item.Properties[0].NameStart) : LineIndent(text, item.Start) + "  ";

    /// <summary>The file's indent unit: the indentation of the root's first member, else two spaces.</summary>
    private static string IndentUnit(string text, HmiJsonSpan root)
        => root.Properties.Count > 0 && LineIndent(text, root.Properties[0].NameStart) is { Length: > 0 } indent ? indent : "  ";

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierPattern();
}
