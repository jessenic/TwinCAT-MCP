using System.Globalization;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Project;

/// <summary>A dependency file (stylesheet, JavaScript) the framework loads for the whole project.</summary>
public sealed record HmiDependencyFile(string Name, string? Type);

/// <summary>A theme and the resources (theme files, stylesheets) it consists of.</summary>
public sealed record HmiTheme(string Name, IReadOnlyList<HmiDependencyFile> Resources);

/// <summary>
/// An internal (client-side) symbol from tchmiconfig symbols.internal. <see cref="ValueSummary"/> is the default value
/// as compact JSON, cut to 80 characters: enough to recognise it without dumping a large recipe structure.
/// </summary>
public sealed record HmiInternalSymbol(string Name, string? Type, string? ValueSummary, bool Persist, bool ReadOnly);

/// <summary>
/// Properties/tchmiconfig.json: what the framework loads at runtime. The IDE rebuilds it from the project tree, so a
/// file that is in the .hmiproj but missing here (or the other way round) is a registration problem the runtime will
/// show as "Required TargetUserControl ... is missing" or a function that is never found.
/// </summary>
public sealed record HmiConfig(
    IReadOnlyList<string> Views,
    IReadOnlyList<string> Content,
    IReadOnlyList<string> UserControls,
    IReadOnlyList<string> UserFunctions,
    IReadOnlyList<HmiDependencyFile> DependencyFiles,
    IReadOnlyList<HmiTheme> Themes,
    string? ActiveTheme,
    IReadOnlyDictionary<string, string> Languages,
    string? StartupView,
    string? LoginPage,
    IReadOnlyList<HmiInternalSymbol> InternalSymbols,
    int? ViewportWidth,
    int? ViewportHeight)
{
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // Symbol names a project uses for credentials (a login page keeping a default password, say) never get a value.
    private static readonly string[] SensitiveNameParts = ["PASSWORD", "SECRET", "TOKEN", "KEY", "SALT", "CERTIFICATE"];

    // Non-ASCII recipe and text values stay readable ("Démarrer" rather than a JSON \u escape).
    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Reads the file; reports a missing or broken file as an issue and returns null instead of throwing.</summary>
    public static HmiConfig? TryLoad(string path, List<HmiProjectIssue> issues)
    {
        const string url = "Properties/tchmiconfig.json";
        if (!File.Exists(path))
        {
            issues.Add(new HmiProjectIssue("MISSING_CONFIG", HmiIssueSeverity.Error, url, "Properties/tchmiconfig.json does not exist; registrations cannot be checked."));
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), Options);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("The root is not an object.");
            return Parse(document.RootElement);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            issues.Add(new HmiProjectIssue("INVALID_CONFIG", HmiIssueSeverity.Error, url, $"Properties/tchmiconfig.json could not be read: {HmiProject.Describe(e)}"));
            return null;
        }
    }

    internal static HmiConfig Parse(JsonElement root)
    {
        var themes = new List<HmiTheme>();
        if (Property(root, "themes") is { ValueKind: JsonValueKind.Object } themeObject)
            foreach (var theme in themeObject.EnumerateObject())
                themes.Add(new HmiTheme(theme.Name, ParseDependencyFiles(Property(theme.Value, "resources"))));

        var languages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Property(root, "languages") is { ValueKind: JsonValueKind.Object } languageObject)
            foreach (var language in languageObject.EnumerateObject())
                if (language.Value.ValueKind == JsonValueKind.String)
                    languages[language.Name] = language.Value.GetString()!;

        var symbols = new List<HmiInternalSymbol>();
        if (Property(Property(root, "symbols"), "internal") is { ValueKind: JsonValueKind.Object } internalSymbols)
            foreach (var symbol in internalSymbols.EnumerateObject())
                symbols.Add(InternalSymbol(symbol.Name, symbol.Value));

        var viewport = Property(Property(root, "creatorSettings"), "viewport");
        return new HmiConfig(
            Urls(Property(root, "views")),
            Urls(Property(root, "content")),
            Urls(Property(root, "userControls")),
            Urls(Property(root, "userFunctions")),
            ParseDependencyFiles(Property(root, "dependencyFiles")),
            themes,
            String(Property(root, "activeTheme")),
            languages,
            String(Property(root, "startupView")),
            String(Property(root, "loginPage")),
            symbols,
            Int(Property(viewport, "defaultWidth")),
            Int(Property(viewport, "defaultHeight")));
    }

    private static HmiInternalSymbol InternalSymbol(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return new HmiInternalSymbol(name, null, null, false, false);
        var sensitive = SensitiveNameParts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
        string? summary = null;
        if (!sensitive && value.TryGetProperty("value", out var v))
        {
            summary = v.GetRawText();
            if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                summary = JsonSerializer.Serialize(v, CompactJson);
            if (summary.Length > 80)
            {
                // Never cut between the halves of a surrogate pair: the summary is serialized to JSON for the agent.
                var cut = char.IsHighSurrogate(summary[76]) ? 76 : 77;
                summary = summary[..cut] + "...";
            }
        }
        return new HmiInternalSymbol(name, String(Property(value, "type")), summary,
            Property(value, "persist") is { ValueKind: JsonValueKind.True },
            Property(value, "readonly") is { ValueKind: JsonValueKind.True });
    }

    /// <summary>Every project file the config points at, with where it is referenced, for stale-entry checks.</summary>
    internal IEnumerable<(string Url, string Where)> ReferencedFiles()
    {
        foreach (var url in Views) yield return (url, "views");
        foreach (var url in Content) yield return (url, "content");
        foreach (var url in UserControls) yield return (url, "userControls");
        foreach (var url in UserFunctions) yield return (url, "userFunctions");
        foreach (var file in DependencyFiles) yield return (file.Name, "dependencyFiles");
        foreach (var theme in Themes)
        foreach (var resource in theme.Resources)
            yield return (resource.Name, $"themes.{theme.Name}");
        foreach (var (locale, file) in Languages) yield return (file, $"languages.{locale}");
        if (StartupView is not null) yield return (StartupView, "startupView");
        if (LoginPage is not null) yield return (LoginPage, "loginPage");
    }

    private static JsonElement? Property(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

    private static string? String(JsonElement? element)
        => element is { ValueKind: JsonValueKind.String } e && !string.IsNullOrWhiteSpace(e.GetString()) ? e.GetString() : null;

    private static int? Int(JsonElement? element)
        => element is { ValueKind: JsonValueKind.Number } e && e.TryGetInt32(out var v) ? v
            : element is { ValueKind: JsonValueKind.String } s && int.TryParse(s.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;

    /// <summary>[{ "url": "..." }, ...] (older files also use plain strings).</summary>
    private static List<string> Urls(JsonElement? array)
    {
        var result = new List<string>();
        if (array is not { ValueKind: JsonValueKind.Array } a)
            return result;
        foreach (var entry in a.EnumerateArray())
        {
            var url = entry.ValueKind == JsonValueKind.String ? entry.GetString() : String(Property(entry, "url"));
            if (!string.IsNullOrWhiteSpace(url))
                result.Add(url);
        }
        return result;
    }

    private static List<HmiDependencyFile> ParseDependencyFiles(JsonElement? array)
    {
        var result = new List<HmiDependencyFile>();
        if (array is not { ValueKind: JsonValueKind.Array } a)
            return result;
        foreach (var entry in a.EnumerateArray())
            if (String(Property(entry, "name")) is { } name)
                result.Add(new HmiDependencyFile(name, String(Property(entry, "type"))));
        return result;
    }
}
