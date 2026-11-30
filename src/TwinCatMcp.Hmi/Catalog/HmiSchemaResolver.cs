using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Catalog;

/// <summary>What a type ref amounts to for someone writing page markup.</summary>
public enum HmiTypeKind
{
    Unknown,
    Any,
    Null,
    String,
    Number,
    Integer,
    Boolean,
    Enum,
    Object,
    Array,

    /// <summary>
    /// A server symbol (schema with <c>frameworkInstanceOf: "TcHmi.Symbol"</c>, e.g. TcHmiButton's StateSymbol). The
    /// control takes the symbol itself, not its value, so the attribute is always a single binding written inline:
    /// <c>data-tchmi-state-symbol="%s%PLC1.MAIN.bRun%/s%"</c>. The schema says "type": "object", but it is never a
    /// script block: the corpus has 345 such attributes, all inline bindings, and not one script block.
    /// </summary>
    Symbol,

    /// <summary>
    /// A control instance (schema with <c>frameworkInstanceOf: "TcHmi.Controls.System.TcHmiControl"</c>, e.g. a
    /// keyboard's or navigation bar's target control). There is no literal for it: the value is a single
    /// %ctrl%Id%/ctrl% binding written inline (all 18 such values in the corpus), never a script block.
    /// </summary>
    Control,
}

/// <summary>A resolved tchmi:* type ref.</summary>
/// <param name="Found">False when no schema defines the ref; Kind may still be guessed from a well-known general name.</param>
/// <param name="Summary">One-line type for attribute listings: "String", "enum Left|Center|Right", "object (SolidColor)", "array of Number".</param>
/// <param name="IsComplex">
/// Object and array values cannot be written inline as data-tchmi-* attributes: the designer and the runtime expect
/// a literal value in a &lt;script data-tchmi-target-attribute="…" type="application/json"&gt; block. A single
/// binding (%s%…%/s%, %ctrl%…%/ctrl%, %pp%…%/pp%, %f%…%/f%) is still written inline. False for
/// <see cref="HmiTypeKind.Symbol"/> and <see cref="HmiTypeKind.Control"/>, which only ever take an inline binding.
/// </param>
/// <param name="SchemaJson">The definition, indented, without designer-only keys and shortened when very large.</param>
/// <param name="SourceFile">The schema file that defined it.</param>
public sealed record HmiTypeInfo(
    string TypeRef,
    string? Namespace,
    string? Name,
    bool Found,
    HmiTypeKind Kind,
    string Summary,
    bool IsComplex,
    IReadOnlyList<string> EnumValues,
    string? SchemaJson,
    string? SourceFile);

/// <summary>
/// Resolves the type refs that control, user-control and function descriptions use. TE2000 has three schema
/// namespaces, each spread over files:
/// <list type="bullet">
/// <item><c>tchmi:framework</c>: the union of every client package's Types.Schema.json (Framework's root one,
/// each control's and each package's). The IDE merges them into Properties\tchmi.framework.Schema.json, which is
/// read last to fill gaps (and is all there is when packages are not restored).</item>
/// <item><c>tchmi:general</c>: primitives and PLC types (String, Number, INT16, …), shipped only in the
/// Server.Engineering package next to TcHmiSrv.exe.</item>
/// <item><c>tchmi:project</c>: Properties\tchmi.project.Schema.json, which the IDE writes on project load with one
/// definition per user control.</item>
/// <item><c>tchmi:server</c>: TcHmiSrv.Schema.json next to the general schema (event filters and the like).</item>
/// </list>
/// A local "#/definitions/X" ref inside a file means the namespace that file belongs to.
/// </summary>
public sealed class HmiSchemaResolver
{
    public const string Framework = "tchmi:framework";
    public const string General = "tchmi:general";
    public const string Project = "tchmi:project";
    public const string Server = "tchmi:server";

    private const int MaxDepth = 12;
    private const int MaxSchemaChars = 6000;
    private const int MaxEnumValuesInSummary = 12;

    private static readonly HashSet<string> DesignerOnlyKeys = new(StringComparer.Ordinal)
    {
        "$schema", "propertiesMeta", "engineeringColumns", "displayPriority", "convert",
    };

    private readonly Dictionary<string, Dictionary<string, (JsonElement Definition, string Source)>> _namespaces = new(StringComparer.OrdinalIgnoreCase);
    // Concurrent: a loaded catalog is cached and shared, and MCP tool calls can resolve types on several threads.
    private readonly ConcurrentDictionary<string, HmiTypeInfo> _cache = new(StringComparer.Ordinal);
    private readonly List<string> _files = [];

    /// <summary>Schema files read, in the order they were merged.</summary>
    public IReadOnlyList<string> SchemaFiles => _files;

    /// <summary>Number of definitions known per namespace.</summary>
    public IReadOnlyDictionary<string, int> DefinitionCounts => _namespaces.ToDictionary(n => n.Key, n => n.Value.Count);

    /// <summary>
    /// Adds a schema file's definitions to a namespace. Earlier files win: callers add the pinned packages first and
    /// the IDE's merged copies last, so a stale merged file never overrides the package that is actually pinned.
    /// </summary>
    internal void AddFile(string @namespace, string path, List<string> warnings)
    {
        if (!CatalogFiles.TryRead(path, out var root, out var error))
        {
            warnings.Add(error!);
            return;
        }
        if (root.Prop("definitions") is not { ValueKind: JsonValueKind.Object } definitions)
            return;
        if (!_namespaces.TryGetValue(@namespace, out var target))
            _namespaces[@namespace] = target = new(StringComparer.Ordinal);
        foreach (var definition in definitions.EnumerateObject())
            target.TryAdd(definition.Name, (definition.Value, path));
        _files.Add(path);
        _cache.Clear();
    }

    /// <summary>
    /// Resolves "tchmi:framework#/definitions/HorizontalAlignment" and the like. Never throws: an unknown ref comes
    /// back with Found=false and Kind Unknown (or a guess for well-known general names when the server package
    /// that defines them is not restored).
    /// </summary>
    public HmiTypeInfo Resolve(string typeRef)
    {
        typeRef = typeRef.Trim();
        if (_cache.TryGetValue(typeRef, out var cached))
            return cached;

        var (ns, pointer) = SplitRef(typeRef, Framework);
        var name = pointer.Length > 1 && pointer[0] == "definitions" ? pointer[1] : pointer.LastOrDefault();
        HmiTypeInfo info;
        if (Lookup(ns, pointer) is { } found)
        {
            var shape = Classify(found.Node, ns, 0);
            info = new HmiTypeInfo(typeRef, ns, name, true, shape.Kind, Summarize(shape, ns, name), IsComplexKind(shape.Kind),
                shape.EnumValues, TrimmedJson(found.Node), found.Source);
        }
        else
        {
            var kind = Guess(ns, name);
            info = new HmiTypeInfo(typeRef, ns, name, false, kind,
                kind == HmiTypeKind.Unknown ? $"{name ?? typeRef} (unresolved)" : name!, IsComplexKind(kind), [], null, null);
        }
        _cache[typeRef] = info;
        return info;
    }

    private static bool IsComplexKind(HmiTypeKind kind) => kind is HmiTypeKind.Object or HmiTypeKind.Array;

    private static (string Namespace, string[] Pointer) SplitRef(string typeRef, string contextNamespace)
    {
        var hash = typeRef.IndexOf('#');
        var ns = hash > 0 ? typeRef[..hash] : hash == 0 ? contextNamespace : typeRef;
        var fragment = hash >= 0 ? typeRef[(hash + 1)..] : "";
        var pointer = fragment.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Replace("~1", "/").Replace("~0", "~"))
            .ToArray();
        return (ns, pointer);
    }

    private (JsonElement Node, string Source)? Lookup(string ns, string[] pointer)
    {
        if (pointer.Length < 2 || pointer[0] != "definitions" || !_namespaces.TryGetValue(ns, out var definitions)
            || !definitions.TryGetValue(pointer[1], out var entry))
            return null;
        var node = entry.Definition;
        foreach (var segment in pointer.Skip(2))
        {
            if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty(segment, out var child))
                node = child;
            else if (node.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index < node.GetArrayLength())
                node = node[index];
            else
                return null;
        }
        return (node, entry.Source);
    }

    /// <summary>The structural kind of a schema node, following $ref and the anyOf/oneOf/allOf combinators.</summary>
    /// <param name="Items">
    /// Summary of an array's item type, of a symbol's value type (frameworkSymbolSubType) or a control's type name.
    /// </param>
    private sealed record Shape(HmiTypeKind Kind, IReadOnlyList<string> EnumValues, string? Items = null, string? RefName = null);

    /// <summary>The framework class a symbol schema is an instance of; see <see cref="HmiTypeKind.Symbol"/>.</summary>
    private const string SymbolInstance = "TcHmi.Symbol";

    /// <summary>The framework class a control reference is an instance of; see <see cref="HmiTypeKind.Control"/>.</summary>
    private const string ControlInstance = "TcHmi.Controls.System.TcHmiControl";

    private Shape Classify(JsonElement node, string ns, int depth)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object)
            return new Shape(node.ValueKind == JsonValueKind.True ? HmiTypeKind.Any : HmiTypeKind.Unknown, []);

        if (node.Str("frameworkInstanceOf") is SymbolInstance)
            return new Shape(HmiTypeKind.Symbol, []);
        if (node.Str("frameworkInstanceOf") is ControlInstance)
            return new Shape(HmiTypeKind.Control, [], node.Str("frameworkControlType") is { Length: > 0 } control && control != "TcHmiControl" ? control : null);
        // The second half of a symbol's allOf: { "frameworkSymbolSubType": { "$ref": "…Boolean" } }. Carried as Items so
        // that Combine can give the symbol its value type ("symbol of Boolean").
        if (node.Prop("frameworkSymbolSubType") is { ValueKind: JsonValueKind.Object } subType && node.Prop("type") is null)
        {
            var (subNs, subPointer) = subType.Str("$ref") is { } subRef ? SplitRef(subRef, ns) : (ns, Array.Empty<string>());
            return new Shape(HmiTypeKind.Any, [], Summarize(Classify(subType, ns, depth + 1), subNs, subPointer.LastOrDefault()));
        }

        if (node.Prop("enum") is { ValueKind: JsonValueKind.Array } values)
            return new Shape(HmiTypeKind.Enum, values.EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()).ToList());

        if (node.Str("$ref") is { } reference)
        {
            var (refNs, pointer) = SplitRef(reference, ns);
            if (Lookup(refNs, pointer) is not { } target)
            {
                var name = pointer.LastOrDefault();
                var guess = Guess(refNs, name);
                return new Shape(guess, [], RefName: name);
            }
            var shape = Classify(target.Node, refNs, depth + 1);
            return shape.RefName is null && pointer.Length == 2 ? shape with { RefName = pointer[1] } : shape;
        }

        foreach (var combinator in new[] { "anyOf", "oneOf" })
            if (node.Prop(combinator) is { ValueKind: JsonValueKind.Array } branches)
                return Combine(branches.EnumerateArray().Select(b => Classify(b, ns, depth + 1)).ToList(), preferComplex: true);

        if (node.Prop("allOf") is { ValueKind: JsonValueKind.Array } parts)
        {
            // allOf usually extends a base object with more properties; any object part makes the whole an object.
            var shapes = parts.EnumerateArray().Select(b => Classify(b, ns, depth + 1)).ToList();
            if (node.Prop("properties") is not null)
                shapes.Add(new Shape(HmiTypeKind.Object, []));
            return Combine(shapes, preferComplex: true);
        }

        var type = node.Prop("type") switch
        {
            { ValueKind: JsonValueKind.String } t => t.GetString(),
            { ValueKind: JsonValueKind.Array } list => list.EnumerateArray().Select(t => t.GetString()).FirstOrDefault(t => t != "null")
                ?? "null",
            _ => null,
        };
        switch (type)
        {
            case "object": return new Shape(HmiTypeKind.Object, []);
            case "array":
                string? items = null;
                if (node.Prop("items") is { ValueKind: JsonValueKind.Object } itemNode)
                {
                    var (itemNs, itemPointer) = itemNode.Str("$ref") is { } itemRef ? SplitRef(itemRef, ns) : (ns, Array.Empty<string>());
                    items = Summarize(Classify(itemNode, ns, depth + 1), itemNs, itemPointer.LastOrDefault());
                }
                return new Shape(HmiTypeKind.Array, [], items);
            case "string": return new Shape(HmiTypeKind.String, []);
            case "number": return new Shape(HmiTypeKind.Number, []);
            case "integer": return new Shape(HmiTypeKind.Integer, []);
            case "boolean": return new Shape(HmiTypeKind.Boolean, []);
            case "null": return new Shape(HmiTypeKind.Null, []);
        }
        if (node.Prop("properties") is not null)
            return new Shape(HmiTypeKind.Object, []);
        return new Shape(HmiTypeKind.Any, []);
    }

    /// <summary>
    /// Merges the branches of a union. Null branches only make a value optional; a complex branch makes the value
    /// complex (it must go in a script block); otherwise a plain primitive beats an enum of special values
    /// (Number = anyOf [ "NaN"|"Infinity", number ]).
    /// </summary>
    private static Shape Combine(List<Shape> shapes, bool preferComplex)
    {
        var meaningful = shapes.Where(s => s.Kind is not (HmiTypeKind.Null or HmiTypeKind.Unknown)).ToList();
        if (meaningful.Count == 0)
            return shapes.FirstOrDefault() ?? new Shape(HmiTypeKind.Unknown, []);
        // allOf [ Symbol, { frameworkSymbolSubType } ]: a symbol, whatever else is mixed in, is only ever bound.
        if (meaningful.FirstOrDefault(s => s.Kind == HmiTypeKind.Symbol) is { } symbol)
            return symbol with { Items = symbol.Items ?? meaningful.FirstOrDefault(s => s.Kind == HmiTypeKind.Any && s.Items is not null)?.Items };
        if (meaningful.FirstOrDefault(s => s.Kind == HmiTypeKind.Control) is { } control)
            return control;
        if (preferComplex && meaningful.FirstOrDefault(s => s.Kind is HmiTypeKind.Object or HmiTypeKind.Array) is { } complex)
            return meaningful.All(s => s.Kind == HmiTypeKind.Array) ? complex : complex with { Kind = HmiTypeKind.Object };
        if (meaningful.FirstOrDefault(s => s.Kind is not (HmiTypeKind.Enum or HmiTypeKind.Any)) is { } primitive)
            return primitive;
        if (meaningful.All(s => s.Kind == HmiTypeKind.Enum))
            return new Shape(HmiTypeKind.Enum, meaningful.SelectMany(s => s.EnumValues).Distinct().ToList());
        return meaningful[0];
    }

    private static string Summarize(Shape shape, string ns, string? name) => shape.Kind switch
    {
        HmiTypeKind.Enum => "enum " + string.Join("|", shape.EnumValues.Take(MaxEnumValuesInSummary))
                            + (shape.EnumValues.Count > MaxEnumValuesInSummary ? "|…" : ""),
        HmiTypeKind.Object => (name ?? shape.RefName) is { } n && n != "Object" ? $"object ({n})" : "object",
        HmiTypeKind.Array => shape.Items is null ? "array" : $"array of {shape.Items}",
        HmiTypeKind.Symbol => shape.Items is null ? "symbol" : $"symbol of {shape.Items}",
        HmiTypeKind.Control => shape.Items is null ? "control" : $"control ({shape.Items})",
        // General names carry the PLC width (INT16, STRING(80)); framework names (Id, FontFamily) are aliases.
        _ when string.Equals(ns, General, StringComparison.OrdinalIgnoreCase) && name is not null => name,
        HmiTypeKind.Unknown => name ?? "unknown",
        _ => shape.Kind.ToString(),
    };

    /// <summary>
    /// The kind of a ref no schema on disk defines, for projects whose Server.Engineering package (the only one that
    /// ships tchmi.general.Schema.json) is not restored; without this every String attribute would show as unknown.
    /// tchmi:general names are guessed as below. tchmi:server refs to PLC types ("PLC1.ARRAY (0..3) OF STRING(80)", "ADS-PLC.STRING-64") come from the running server's symbol
    /// list, which is not on disk: the part after the symbol domain is guessed the same way, so arrays are still
    /// flagged complex and plain PLC types keep a kind. Structs stay Unknown.
    /// </summary>
    private static HmiTypeKind Guess(string ns, string? name)
    {
        if (name is null)
            return HmiTypeKind.Unknown;
        if (string.Equals(ns, General, StringComparison.OrdinalIgnoreCase))
            return GuessGeneral(name);
        if (string.Equals(ns, Framework, StringComparison.OrdinalIgnoreCase))
            return name switch { "Symbol" => HmiTypeKind.Symbol, "Control" => HmiTypeKind.Control, _ => HmiTypeKind.Unknown };
        if (!string.Equals(ns, Server, StringComparison.OrdinalIgnoreCase))
            return HmiTypeKind.Unknown;
        // TcHmiSrv.Schema.json's filter types (TcHmiEventGrid, TcHmiRecipeSelect, …) are arrays of conditions; projects
        // without Server.Engineering restored write them as script blocks (56 in the corpus) like any array.
        if (name is "filter" or "eventFilter")
            return HmiTypeKind.Array;
        var dot = name.IndexOf('.');
        var type = dot >= 0 ? name[(dot + 1)..] : name;
        return type.StartsWith("ARRAY", StringComparison.OrdinalIgnoreCase) ? HmiTypeKind.Array
            : GuessGeneral(type) is var kind and not HmiTypeKind.Any and not HmiTypeKind.Object ? kind : HmiTypeKind.Unknown;
    }

    internal static HmiTypeKind GuessGeneral(string name)
    {
        var upper = name.ToUpperInvariant();
        if (upper.StartsWith("ARRAY", StringComparison.Ordinal))
            return HmiTypeKind.Array;
        return upper switch
        {
            "ANY" => HmiTypeKind.Any,
            "NULL" or "VOID" => HmiTypeKind.Null,
            "STRING" or "DATETIME" or "TIMESPAN" or "WSTRING" => HmiTypeKind.String,
            "BOOLEAN" or "BOOL" or "BIT" => HmiTypeKind.Boolean,
            "NUMBER" or "REAL" or "LREAL" or "FLOAT" or "DOUBLE" => HmiTypeKind.Number,
            "INTEGER" => HmiTypeKind.Integer,
            "OBJECT" => HmiTypeKind.Object,
            "ARRAY" => HmiTypeKind.Array,
            _ when upper.StartsWith("STRING(", StringComparison.Ordinal) || upper.StartsWith("WSTRING(", StringComparison.Ordinal)
                || upper.StartsWith("STRING-", StringComparison.Ordinal) || upper.StartsWith("WSTRING-", StringComparison.Ordinal) => HmiTypeKind.String,
            // Whole-name patterns, not prefixes: "IntervalData" or "RealValues" (a PLC struct) is not a number.
            _ when Regex.IsMatch(upper, "^L?REAL(32|64)?$") => HmiTypeKind.Number,
            _ when Regex.IsMatch(upper, "^U?[SDL]?INT(8|16|32|64)?$")
                || upper is "BYTE" or "WORD" or "DWORD" or "LWORD" => HmiTypeKind.Integer,
            _ => HmiTypeKind.Unknown,
        };
    }

    /// <summary>
    /// The definition as indented JSON without designer-only keys (property sheets, engineering columns,
    /// framework* hints). Very large definitions (trigger actions, chart configs) first lose their descriptions
    /// and are then cut, marked with a trailing comment line, so the result stays readable in a tool answer.
    /// </summary>
    private static string TrimmedJson(JsonElement node)
    {
        var text = Write(node, keepDescriptions: true);
        if (text.Length > MaxSchemaChars)
            text = Write(node, keepDescriptions: false);
        if (text.Length > MaxSchemaChars)
            text = text[..MaxSchemaChars] + $"\n// … trimmed, {text.Length - MaxSchemaChars} more characters";
        return text;
    }

    private static string Write(JsonElement node, bool keepDescriptions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteFiltered(writer, node, keepDescriptions);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteFiltered(Utf8JsonWriter writer, JsonElement node, bool keepDescriptions)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    if (DesignerOnlyKeys.Contains(property.Name) || property.Name.StartsWith("framework", StringComparison.Ordinal)
                        || property.Name.StartsWith("engineering", StringComparison.Ordinal)
                        || !keepDescriptions && property.Name == "description" && property.Value.ValueKind == JsonValueKind.String)
                        continue;
                    writer.WritePropertyName(property.Name);
                    WriteFiltered(writer, property.Value, keepDescriptions);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray())
                    WriteFiltered(writer, item, keepDescriptions);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}
