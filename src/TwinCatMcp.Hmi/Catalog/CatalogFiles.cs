using System.Text.Json;

namespace TwinCatMcp.Hmi.Catalog;

/// <summary>
/// File and JSON helpers for the catalog. Beckhoff's description files are hand-maintained JSON: some carry a BOM,
/// a few have trailing commas or comments, and older ones leave out properties newer ones always write, so every
/// read is lenient and every property is optional.
/// </summary>
internal static class CatalogFiles
{
    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Parses a JSON file; returns false with the reason instead of throwing, so one bad file never hides a catalog.</summary>
    public static bool TryRead(string path, out JsonElement root, out string? error)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), Options);
            root = document.RootElement.Clone();
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            root = default;
            error = $"{path}: {ex.Message}";
            return false;
        }
    }

    public static JsonElement? Prop(this JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    public static string? Str(this JsonElement element, string name)
        => element.Prop(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>A boolean property; also accepts "true"/"false" strings, which some generated files contain.</summary>
    public static bool? Bool(this JsonElement element, string name) => element.Prop(name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.String } s when bool.TryParse(s.GetString(), out var b) => b,
        _ => null,
    };

    public static double? Number(this JsonElement element, string name)
        => element.Prop(name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;

    /// <summary>The property's JSON text, or null when it is missing or JSON null.</summary>
    public static string? Raw(this JsonElement element, string name)
        => element.Prop(name) is { } value && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value.GetRawText() : null;

    /// <summary>A scalar as text whatever its JSON kind ("Standard", true -> "true"); null for missing or null.</summary>
    public static string? Text(this JsonElement element, string name) => element.Prop(name) switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { } other => other.GetRawText(),
        null => null,
    };

    public static IEnumerable<JsonElement> Array(this JsonElement element, string name)
        => element.Prop(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    /// <summary>
    /// Files under an HMI project, skipping build output, packages, server working folders and backups
    /// (<see cref="HmiPaths.IsIgnoredDirectory"/>) and the top-level Server folder: it holds the server
    /// configuration with private keys and password hashes, and never a control or function description.
    /// </summary>
    public static IEnumerable<string> EnumerateProjectFiles(string projectDirectory, string pattern)
    {
        var pending = new Stack<string>();
        pending.Push(projectDirectory);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(dir, pattern);
                dirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
                yield return file;
            foreach (var sub in dirs.OrderDescending(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (HmiPaths.IsIgnoredDirectory(name))
                    continue;
                if (string.Equals(dir, projectDirectory, StringComparison.OrdinalIgnoreCase) && string.Equals(name, "Server", StringComparison.OrdinalIgnoreCase))
                    continue;
                // Junctions and symbolic links are not followed: one pointing at an ancestor (a shared "Common"
                // folder linked back into the tree) would list every file again on each level until the path
                // gets too long, and a linked folder outside the project is not part of it.
                if (IsLink(sub))
                    continue;
                pending.Push(sub);
            }
        }
    }

    /// <summary>
    /// A junction or symbolic link. LinkTarget rather than the ReparsePoint attribute: OneDrive marks ordinary
    /// cloud folders as reparse points too, and those must still be read.
    /// </summary>
    private static bool IsLink(string directory)
    {
        try { return new DirectoryInfo(directory).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Edit distance for "did you mean" suggestions on type and function names.</summary>
    public static int Distance(string a, string b)
    {
        a = a.ToLowerInvariant();
        b = b.ToLowerInvariant();
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>
    /// Ranks candidate names against a query that matched nothing: substring hits first, then small edit distances.
    /// Each candidate is (key to compare, value to return).
    /// </summary>
    public static IReadOnlyList<string> CloseMatches(string query, IEnumerable<(string Key, string Value)> candidates, int max)
    {
        var q = query.Trim();
        // The extension goes first: after the split at the last dot, "Controls/Moto.usercontrol" would
        // otherwise be compared as "usercontrol".
        if (q.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            q = q[..^".usercontrol".Length];
        var lastDot = q.LastIndexOfAny(['.', '/', '\\']);
        var shortQuery = lastDot >= 0 ? q[(lastDot + 1)..] : q;
        if (shortQuery.Length == 0)
            return [];
        var limit = Math.Max(2, shortQuery.Length / 3);
        return candidates
            .Select(c => (c.Value, Score: c.Key.Contains(shortQuery, StringComparison.OrdinalIgnoreCase) || shortQuery.Contains(c.Key, StringComparison.OrdinalIgnoreCase) && c.Key.Length >= 4
                ? 0
                : Distance(shortQuery, c.Key)))
            .Where(x => x.Score <= limit)
            .OrderBy(x => x.Score).ThenBy(x => x.Value, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
    }
}
