using System.Collections.Concurrent;
using System.Text.Json;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>The outcome of checking a dependent JSON file against the Framework package's schema.</summary>
/// <param name="SchemaPath">The schema used, or null when the Framework package is not restored (nothing was checked).</param>
/// <param name="ParseError">The text is not JSON at all.</param>
public sealed record HmiSchemaCheck(string? SchemaPath, IReadOnlyList<string> Errors, string? ParseError)
{
    public bool Checked => SchemaPath is not null && ParseError is null;
    public bool IsValid => ParseError is null && Errors.Count == 0;
}

/// <summary>
/// The JSON schemas the project's own Framework package ships in runtimes\native1.12-tchmi\Schema
/// (FunctionDescription.Schema.json for *.function.json, UserControlConfig.Schema.json for *.usercontrol.json). The
/// framework silently drops a .function.json that does not follow its schema, so generated files are checked against
/// exactly the version the project loads.
/// </summary>
public static class HmiFrameworkSchemas
{
    public const string FunctionDescription = "FunctionDescription.Schema.json";
    public const string UserControlConfig = "UserControlConfig.Schema.json";

    private static readonly ConcurrentDictionary<string, (DateTime Written, string Text)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Framework package's runtime folder (…\runtimes\native1.12-tchmi), or null when it is not restored.</summary>
    public static string? RuntimePath(HmiPackageSet packages)
        => packages.Find(HmiPackages.FrameworkId)?.RuntimePath is { } runtime && Directory.Exists(runtime) ? runtime : null;

    /// <summary>Full path of a schema file of the Framework package, or null.</summary>
    public static string? Find(HmiPackageSet packages, string schemaFile)
        => RuntimePath(packages) is { } runtime && Path.Combine(runtime, "Schema", schemaFile) is var path && File.Exists(path) ? path : null;

    /// <summary>
    /// The Framework runtime folder relative to <paramref name="fromDirectory"/> with forward slashes, as TE2000's
    /// item templates write $relativedestinationdirectory$ ("../Packages/Beckhoff.TwinCAT.HMI.Framework.14.4.5/runtimes/native1.12-tchmi").
    /// </summary>
    public static string? RelativeRuntimePath(HmiPackageSet packages, string fromDirectory)
        => RuntimePath(packages) is { } runtime ? Path.GetRelativePath(fromDirectory, runtime).Replace('\\', '/') : null;

    /// <summary>Checks <paramref name="json"/> against the schema; with no restored Framework, returns an unchecked result.</summary>
    public static HmiSchemaCheck Check(string json, HmiPackageSet packages, string schemaFile) => Check(json, packages, schemaFile, 25);

    /// <summary>As <see cref="Check(string, HmiPackageSet, string)"/>, reporting at most <paramref name="maxErrors"/> problems.</summary>
    public static HmiSchemaCheck Check(string json, HmiPackageSet packages, string schemaFile, int maxErrors)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json, HmiJsonSchema.Options); }
        catch (JsonException ex) { return new HmiSchemaCheck(Find(packages, schemaFile), [], ex.Message); }
        using (document)
        {
            var schemaPath = Find(packages, schemaFile);
            if (schemaPath is null)
                return new HmiSchemaCheck(null, [], null);
            var schemaText = Load(schemaPath);
            using var schema = JsonDocument.Parse(schemaText, HmiJsonSchema.Options);
            return new HmiSchemaCheck(schemaPath, HmiJsonSchema.Validate(document.RootElement, schema.RootElement, maxErrors), null);
        }
    }

    /// <summary>The schema problems of an edit: those of both versions and the ones the edit added.</summary>
    public sealed record Comparison(HmiSchemaCheck Before, HmiSchemaCheck After, IReadOnlyList<string> Added);

    /// <summary>
    /// Checks both versions of a file and returns the problems <paramref name="afterJson"/> has that
    /// <paramref name="beforeJson"/> did not. Problems are compared by where they are, with array items named by
    /// their "name" member instead of their index, so removing or inserting an item does not turn an untouched
    /// item's old problem into a new one. Both versions are checked completely (not cut off at 25 problems).
    /// </summary>
    public static Comparison Compare(string beforeJson, string afterJson, HmiPackageSet packages, string schemaFile)
    {
        var before = Check(beforeJson, packages, schemaFile, int.MaxValue);
        var after = Check(afterJson, packages, schemaFile, int.MaxValue);
        if (after.ParseError is { } parse)
            return new Comparison(before, after, [parse]);
        var known = Keys(beforeJson, before.Errors).ToHashSet(StringComparer.Ordinal);
        var added = after.Errors.Zip(Keys(afterJson, after.Errors)).Where(p => !known.Contains(p.Second)).Select(p => p.First).ToList();
        return new Comparison(before, after, added);
    }

    private static IEnumerable<string> Keys(string json, IReadOnlyList<string> errors)
    {
        if (errors.Count == 0)
            return [];
        try
        {
            using var document = JsonDocument.Parse(json, HmiJsonSchema.Options);
            return errors.Select(e => Identify(e, document.RootElement)).ToList();
        }
        catch (JsonException) { return errors; }
    }

    /// <summary>"$.parameters[1]: …" becomes "$.parameters[name=data-tchmi-speed]: …" when item 1 has that "name".</summary>
    internal static string Identify(string error, JsonElement root)
    {
        var colon = error.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0 || !error.StartsWith('$'))
            return error;
        var path = error[..colon];
        var key = new System.Text.StringBuilder("$");
        JsonElement? current = root;
        var i = 1;
        while (i < path.Length)
        {
            if (path[i] == '[' && path.IndexOf(']', i) is var close and > 0
                && int.TryParse(path.AsSpan(i + 1, close - i - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
            {
                JsonElement? item = current is { ValueKind: JsonValueKind.Array } array && index < array.GetArrayLength() ? array[index] : null;
                if (item is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    key.Append("[name=").Append(name.GetString()).Append(']');
                else
                    key.Append(path, i, close - i + 1);
                current = item;
                i = close + 1;
            }
            else if (path[i] == '.')
            {
                var end = i + 1;
                while (end < path.Length && path[end] is not ('.' or '['))
                    end++;
                var member = path[(i + 1)..end];
                key.Append('.').Append(member);
                current = current is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(member, out var child) ? child : null;
                i = end;
            }
            else
            {
                key.Append(path, i, path.Length - i);
                break;
            }
        }
        return key.Append(error, colon, error.Length - colon).ToString();
    }

    private static string Load(string path)
    {
        var written = File.GetLastWriteTimeUtc(path);
        if (Cache.TryGetValue(path, out var cached) && cached.Written == written)
            return cached.Text;
        var text = File.ReadAllText(path);
        Cache[path] = (written, text);
        return text;
    }
}
