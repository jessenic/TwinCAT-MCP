using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>
/// A small JSON Schema (draft-04) validator for the schemas TE2000 ships in the Framework package
/// (FunctionDescription.Schema.json, UserControlConfig.Schema.json). It covers the keywords those schemas use:
/// type, enum, properties, required, additionalProperties, patternProperties, items, min/maxItems,
/// min/maxLength, pattern, minimum/maximum (with the draft-04 exclusive flags), anyOf, oneOf, allOf, not and local
/// $ref ("#/definitions/…"). Unknown keywords are ignored, as the specification says.
/// </summary>
public static class HmiJsonSchema
{
    /// <summary>The ways <paramref name="instance"/> breaks <paramref name="schema"/>, at most <paramref name="max"/>; empty when it is valid.</summary>
    public static IReadOnlyList<string> Validate(JsonElement instance, JsonElement schema, int max = 25)
    {
        var errors = new List<string>();
        Check(instance, schema, schema, "$", errors, max);
        return errors;
    }

    /// <summary>Parses both texts (comments and trailing commas allowed) and validates.</summary>
    public static IReadOnlyList<string> Validate(string instanceJson, string schemaJson, int max = 25)
    {
        using var instance = JsonDocument.Parse(instanceJson, Options);
        using var schema = JsonDocument.Parse(schemaJson, Options);
        return Validate(instance.RootElement, schema.RootElement, max);
    }

    internal static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static bool Check(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> errors, int max)
    {
        if (errors.Count >= max)
            return false;
        if (schema.ValueKind == JsonValueKind.False)
        {
            errors.Add($"{path}: no value is allowed here");
            return false;
        }
        if (schema.ValueKind != JsonValueKind.Object)
            return true;
        var start = errors.Count;

        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
        {
            if (Resolve(root, reference.GetString()!) is { } target)
                return Check(value, target, root, path, errors, max);
            return true; // an external reference cannot be followed; it is not this file's fault
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(value, type))
        {
            errors.Add($"{path}: is {Describe(value)}, expected {TypeText(type)}");
            return false;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && !allowed.EnumerateArray().Any(a => JsonElement.DeepEquals(a, value)))
            errors.Add($"{path}: {Short(value)} is not one of {string.Join(", ", allowed.EnumerateArray().Select(Short))}");

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject(value, schema, root, path, errors, max);
                break;
            case JsonValueKind.Array:
                CheckArray(value, schema, root, path, errors, max);
                break;
            case JsonValueKind.String:
                CheckString(value.GetString()!, schema, path, errors);
                break;
            case JsonValueKind.Number:
                CheckNumber(value.GetDouble(), schema, path, errors);
                break;
        }

        if (schema.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
            foreach (var part in allOf.EnumerateArray())
                Check(value, part, root, path, errors, max);
        if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
        {
            var branches = anyOf.EnumerateArray().Select(b => Errors(value, b, root, path, max)).ToList();
            if (!branches.Any(b => b.Count == 0))
                errors.Add($"{path}: matches none of the allowed forms ({string.Join(" | ", branches.Select(b => b.FirstOrDefault() ?? "?"))})");
        }
        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array)
        {
            var branches = oneOf.EnumerateArray().Select(b => Errors(value, b, root, path, max)).ToList();
            var matching = branches.Count(b => b.Count == 0);
            if (matching == 0)
                errors.Add($"{path}: matches none of the allowed forms ({string.Join(" | ", branches.Select(b => b.FirstOrDefault() ?? "?"))})");
            else if (matching > 1)
                errors.Add($"{path}: matches more than one of the exclusive forms");
        }
        if (schema.TryGetProperty("not", out var not) && Errors(value, not, root, path, max).Count == 0)
            errors.Add($"{path}: matches a form that is not allowed");
        return errors.Count == start;
    }

    private static List<string> Errors(JsonElement value, JsonElement schema, JsonElement root, string path, int max)
    {
        var errors = new List<string>();
        Check(value, schema, root, path, errors, max);
        return errors;
    }

    private static void CheckObject(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> errors, int max)
    {
        var properties = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            foreach (var name in required.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!))
                if (!value.TryGetProperty(name, out _))
                    errors.Add($"{path}: missing required property \"{name}\"");

        var patterns = schema.TryGetProperty("patternProperties", out var pp) && pp.ValueKind == JsonValueKind.Object
            ? pp.EnumerateObject().Select(x => (Regex: new Regex(x.Name, RegexOptions.CultureInvariant), Schema: x.Value)).ToList()
            : [];
        var additional = schema.TryGetProperty("additionalProperties", out var a) ? a : (JsonElement?)null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            var childPath = $"{path}.{property.Name}";
            if (!seen.Add(property.Name))
                errors.Add($"{childPath}: the property is written twice");
            var matched = false;
            if (properties is { } props && props.TryGetProperty(property.Name, out var propertySchema))
            {
                matched = true;
                Check(property.Value, propertySchema, root, childPath, errors, max);
            }
            foreach (var (regex, patternSchema) in patterns.Where(x => x.Regex.IsMatch(property.Name)))
            {
                matched = true;
                Check(property.Value, patternSchema, root, childPath, errors, max);
            }
            if (matched || additional is not { } extra)
                continue;
            if (extra.ValueKind == JsonValueKind.False)
                errors.Add($"{childPath}: \"{property.Name}\" is not an allowed property here" +
                           (properties is { } known ? $" (allowed: {string.Join(", ", known.EnumerateObject().Select(k => k.Name))})" : ""));
            else if (extra.ValueKind == JsonValueKind.Object)
                Check(property.Value, extra, root, childPath, errors, max);
        }
    }

    private static void CheckArray(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> errors, int max)
    {
        var count = value.GetArrayLength();
        if (schema.TryGetProperty("minItems", out var minItems) && minItems.TryGetInt32(out var min) && count < min)
            errors.Add($"{path}: has {count} item(s), at least {min} required");
        if (schema.TryGetProperty("maxItems", out var maxItems) && maxItems.TryGetInt32(out var most) && count > most)
            errors.Add($"{path}: has {count} item(s), at most {most} allowed");
        if (!schema.TryGetProperty("items", out var items))
            return;
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var itemSchema = items.ValueKind == JsonValueKind.Array
                ? (index < items.GetArrayLength() ? items[index] : (JsonElement?)null)
                : items;
            if (itemSchema is { } s)
                Check(item, s, root, $"{path}[{index}]", errors, max);
            index++;
        }
    }

    private static void CheckString(string text, JsonElement schema, string path, List<string> errors)
    {
        var length = new StringInfo(text).LengthInTextElements;
        if (schema.TryGetProperty("minLength", out var minLength) && minLength.TryGetInt32(out var min) && length < min)
            errors.Add($"{path}: \"{text}\" is shorter than {min} character(s)");
        if (schema.TryGetProperty("maxLength", out var maxLength) && maxLength.TryGetInt32(out var most) && length > most)
            errors.Add($"{path}: is longer than {most} character(s)");
        if (schema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String
            && !Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant))
            errors.Add($"{path}: \"{text}\" does not match the pattern {pattern.GetString()}");
    }

    private static void CheckNumber(double number, JsonElement schema, string path, List<string> errors)
    {
        if (schema.TryGetProperty("minimum", out var minimum) && minimum.TryGetDouble(out var min))
        {
            var exclusive = schema.TryGetProperty("exclusiveMinimum", out var ex) && ex.ValueKind == JsonValueKind.True;
            if (exclusive ? number <= min : number < min)
                errors.Add($"{path}: {number.ToString(CultureInfo.InvariantCulture)} is below the minimum {min.ToString(CultureInfo.InvariantCulture)}");
        }
        if (schema.TryGetProperty("maximum", out var maximum) && maximum.TryGetDouble(out var max))
        {
            var exclusive = schema.TryGetProperty("exclusiveMaximum", out var ex) && ex.ValueKind == JsonValueKind.True;
            if (exclusive ? number >= max : number > max)
                errors.Add($"{path}: {number.ToString(CultureInfo.InvariantCulture)} is above the maximum {max.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static bool MatchesType(JsonElement value, JsonElement type)
    {
        if (type.ValueKind == JsonValueKind.Array)
            return type.EnumerateArray().Any(t => MatchesType(value, t));
        if (type.ValueKind != JsonValueKind.String)
            return true;
        return type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && Math.Floor(d) == d,
            _ => true,
        };
    }

    private static JsonElement? Resolve(JsonElement root, string reference)
    {
        if (reference == "#")
            return root;
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
            return null;
        var current = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var segment = Uri.UnescapeDataString(raw).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
                current = next;
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var i) && i < current.GetArrayLength())
                current = current[i];
            else
                return null;
        }
        return current;
    }

    private static string TypeText(JsonElement type)
        => type.ValueKind == JsonValueKind.Array ? string.Join(" or ", type.EnumerateArray().Select(t => t.GetString())) : type.GetString() ?? "?";

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => $"a string ({Short(value)})",
        JsonValueKind.Number => $"a number ({value.GetRawText()})",
        JsonValueKind.True or JsonValueKind.False => $"a boolean ({value.GetRawText()})",
        JsonValueKind.Null => "null",
        _ => value.ValueKind.ToString(),
    };

    private static string Short(JsonElement value)
    {
        var raw = value.GetRawText();
        return raw.Length > 40 ? raw[..37] + "..." : raw;
    }
}
