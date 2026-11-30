using System.Text.Json;
using System.Text.Json.Nodes;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Files;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>One step of applying scratch work back.</summary>
/// <param name="Kind">"create" (a new view, content or user control), "write" (a changed file), "config" (settings).</param>
/// <param name="ItemKind">For create: view, content or usercontrol.</param>
/// <param name="Dependents">For create: files that come with the page (a user control's .usercontrol.json).</param>
/// <param name="ExpectedHash">For write: the hash the original must still have (the baseline).</param>
/// <param name="Settings">For config: tchmiconfig.json settings that differ (startupView, activeTheme, loginPage).</param>
public sealed record HmiScratchAction(
    string Kind,
    string Path,
    string Detail,
    string? ItemKind = null,
    IReadOnlyList<string>? DependentFiles = null,
    string? ExpectedHash = null,
    IReadOnlyDictionary<string, string>? Settings = null)
{
    public IReadOnlyList<string> Dependents => DependentFiles ?? [];
}

/// <summary>
/// What <c>apply_hmi_scratch_changes</c> does with the differences of a scratch copy: new pages are created through
/// the original's own mode and then written, changed authorable files are written against their baseline hash,
/// changed settings go through set_hmi_project_config. A file whose original changed since the copy was made is a
/// conflict; Server/** and generated files never appear (see <see cref="HmiScratchDiff"/>); deletions and new files
/// of other kinds are skipped with the reason.
/// </summary>
public sealed record HmiScratchApplyPlan(IReadOnlyList<HmiScratchAction> Actions, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Skipped)
{
    public static HmiScratchApplyPlan Build(HmiScratchManifest manifest, IReadOnlyCollection<string>? paths)
    {
        var changes = HmiScratchDiff.Compute(manifest);
        var wanted = paths is { Count: > 0 } ? paths.Select(p => HmiPaths.ToUrl(p.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        bool Selected(string url) => wanted is null || wanted.Contains(url)
                                     || (url.EndsWith(".usercontrol.json", StringComparison.OrdinalIgnoreCase) && wanted.Contains(url[..^".json".Length]));

        var creates = new List<HmiScratchAction>();
        var writes = new List<HmiScratchAction>();
        var configs = new List<HmiScratchAction>();
        var conflicts = new List<string>();
        var skipped = new List<string>();
        var addedPages = changes.Where(c => c.Kind == HmiScratchChangeKind.Added && c.Class == HmiFileClass.Page).Select(c => c.Url)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var change in changes.Where(c => Selected(c.Url)))
        {
            var url = change.Url;
            var name = url.Split('/')[^1];
            if (change.InOriginal)
            {
                // Applied before (or made in the original too): byte-identical there, so not a conflict and nothing to do.
                skipped.Add($"{url}: already in the original.");
                continue;
            }
            if (name.EndsWith(".hmiproj", StringComparison.OrdinalIgnoreCase) && !url.Contains('/'))
            {
                // The creates register the new pages; anything else in the project file is listed, never dropped silently.
                if (ProjectFileResidue(manifest, url, addedPages) is { } residue)
                    skipped.Add($"{url}: {residue}");
                continue;
            }
            if (url.Equals(HmiFilesRegistry.TchmiconfigUrl, StringComparison.OrdinalIgnoreCase))
            {
                var settings = SettingsDiff(manifest, url);
                if (ConfigResidue(manifest, url, addedPages, settings) is { } residue)
                    skipped.Add($"{url}: {residue}");
                if (settings.TryGetValue("loginPage", out var login) && string.IsNullOrWhiteSpace(login))
                {
                    // set_hmi_project_config sets a login page; it cannot clear one.
                    settings.Remove("loginPage");
                    skipped.Add($"{url}: loginPage is cleared in the copy; clearing the login page is not applied (clear it in the original by hand if intended).");
                }
                if (settings.Count == 0)
                    continue;
                if (change.OriginalChanged)
                {
                    conflicts.Add($"{url}: the original's settings file changed since the copy was made.");
                    continue;
                }
                configs.Add(new HmiScratchAction("config", url, string.Join(", ", settings.Select(s => $"{s.Key}={s.Value}")), Settings: settings));
                continue;
            }
            if (change.Kind == HmiScratchChangeKind.Deleted)
            {
                skipped.Add($"{url}: deleted in the copy; deletions are not applied (delete it in the original if that is intended).");
                continue;
            }
            if (change.OriginalChanged)
            {
                conflicts.Add(change.Kind == HmiScratchChangeKind.Added
                    ? $"{url}: the original now has a file there too."
                    : $"{url}: the original changed since the copy was made (now {Short(change.OriginalHash)}, copied {Short(change.BaselineHash)}).");
                continue;
            }
            if (change.Kind == HmiScratchChangeKind.Added)
            {
                if (change.Class == HmiFileClass.Page)
                {
                    var kind = url.EndsWith(".view", StringComparison.OrdinalIgnoreCase) ? "view"
                        : url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase) ? "usercontrol" : "content";
                    var dependents = kind == "usercontrol" && changes.Any(c => c.Kind == HmiScratchChangeKind.Added && c.Url.Equals(url + ".json", StringComparison.OrdinalIgnoreCase))
                        ? new[] { url + ".json" } : [];
                    creates.Add(new HmiScratchAction("create", url, $"new {kind}, registered through the original's mode, then its markup written", kind, dependents));
                    continue;
                }
                if (change.Class == HmiFileClass.DependentJson && url.EndsWith(".usercontrol.json", StringComparison.OrdinalIgnoreCase)
                    && addedPages.Contains(url[..^".json".Length]))
                    continue; // comes with its user control
                skipped.Add($"{url}: new {Describe(change.Class)} files are not applied (new functions come with create_hmi_function; copy other files by hand).");
                continue;
            }
            if (change.Class is HmiFileClass.Page or HmiFileClass.Script or HmiFileClass.Resource or HmiFileClass.DependentJson)
            {
                writes.Add(new HmiScratchAction("write", url, "changed; written with the hash it had when the copy was made", ExpectedHash: change.BaselineHash));
                continue;
            }
            skipped.Add($"{url}: changed, but {Describe(change.Class)} files are not written by the HMI tools.");
        }
        return new HmiScratchApplyPlan([.. creates, .. writes, .. configs], conflicts, skipped);
    }

    /// <summary>The Files-mode settings whose value differs between the copy and the original.</summary>
    private static Dictionary<string, string> SettingsDiff(HmiScratchManifest manifest, string url)
    {
        var copy = ReadSettings(HmiPaths.FullPath(manifest.ProjectDirectory, url));
        var original = ReadSettings(HmiPaths.FullPath(manifest.OriginalProjectDirectory, url));
        return copy.Where(p => !string.Equals(original.GetValueOrDefault(p.Key), p.Value, StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value);
    }

    private static HmiNewItemKind KindOf(string url)
        => url.EndsWith(".view", StringComparison.OrdinalIgnoreCase) ? HmiNewItemKind.View
            : url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase) ? HmiNewItemKind.UserControl : HmiNewItemKind.Content;

    /// <summary>
    /// What the copy's .hmiproj has that the original plus the items of the new pages does not (and the reverse), or
    /// null when the creates reproduce it.
    /// </summary>
    private static string? ProjectFileResidue(HmiScratchManifest manifest, string url, IReadOnlySet<string> addedPages)
    {
        try
        {
            var copyText = File.ReadAllText(HmiPaths.FullPath(manifest.ProjectDirectory, url));
            var originalPath = HmiPaths.FullPath(manifest.OriginalProjectDirectory, url);
            if (!File.Exists(originalPath))
                return "the original has no such project file; project file changes are not applied.";
            var expected = File.ReadAllText(originalPath);
            foreach (var page in addedPages.Order(StringComparer.Ordinal))
                expected = HmiFilesRegistry.AddProjectItems(expected, KindOf(page), page);
            if (expected == copyText)
                return null;
            static HashSet<string> ItemsOf(string text) => HmiProjectFileText.Parse(text).Items
                .Select(i => $"{i.ItemType} {i.Include.TrimEnd('\\')}").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var copyItems = ItemsOf(copyText);
            var expectedItems = ItemsOf(expected);
            var added = copyItems.Except(expectedItems, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            var removed = expectedItems.Except(copyItems, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            var parts = new List<string>();
            if (added.Count > 0)
                parts.Add("items only in the copy: " + string.Join(", ", added));
            if (removed.Count > 0)
                parts.Add("items missing in the copy: " + string.Join(", ", removed));
            if (parts.Count == 0)
                parts.Add("other changes: properties, metadata or formatting, such as the engineering port the IDE rewrites");
            return "project file changes no create reproduces are not applied (" + string.Join("; ", parts) + ").";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return $"the project file could not be compared ({ex.Message}); its changes other than new pages are not applied.";
        }
    }

    /// <summary>
    /// The top-level tchmiconfig.json keys that differ between the copy and the original plus the registry entries
    /// of the new pages and the settings that are applied, or null when nothing else differs.
    /// </summary>
    private static string? ConfigResidue(HmiScratchManifest manifest, string url, IReadOnlySet<string> addedPages, IReadOnlyDictionary<string, string> settings)
    {
        try
        {
            var originalPath = HmiPaths.FullPath(manifest.OriginalProjectDirectory, url);
            if (!File.Exists(originalPath))
                return "the original has no settings file; its changes are not applied.";
            var expected = File.ReadAllText(originalPath);
            foreach (var page in addedPages.Order(StringComparer.Ordinal))
                expected = HmiFilesRegistry.AddRegistryEntry(expected, KindOf(page), page);
            if (settings.Count > 0)
                expected = HmiFilesRegistry.SetConfigValues(expected, settings);
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var copyNode = JsonNode.Parse(File.ReadAllText(HmiPaths.FullPath(manifest.ProjectDirectory, url)), null, options) as JsonObject;
            var expectedNode = JsonNode.Parse(expected, null, options) as JsonObject;
            if (copyNode is null || expectedNode is null)
                return "the settings file is not a JSON object; its changes other than settings and new pages are not applied.";
            var differing = new List<string>();
            foreach (var key in copyNode.Select(p => p.Key).Union(expectedNode.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                copyNode.TryGetPropertyValue(key, out var a);
                expectedNode.TryGetPropertyValue(key, out var b);
                if (JsonNode.DeepEquals(a, b))
                    continue;
                differing.Add(a is JsonArray copyArray && b is JsonArray expectedArray ? $"{key} ({ArrayDetail(copyArray, expectedArray)})" : key);
            }
            return differing.Count == 0
                ? null
                : "changes other than startupView/activeTheme/loginPage and the registry entries of new pages are not applied: " + string.Join(", ", differing) + ".";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or JsonException or ArgumentException)
        {
            return $"the settings file could not be compared ({ex.Message}); its changes other than settings and new pages are not applied.";
        }
    }

    /// <summary>Which entries of a registry array differ, by url where entries have one.</summary>
    private static string ArrayDetail(JsonArray copy, JsonArray expected)
    {
        static string Key(JsonNode? n) => n is JsonObject o && o["url"] is JsonValue v && v.TryGetValue<string>(out var u) ? u : n?.ToJsonString() ?? "null";
        var changed = copy.Where(c => !expected.Any(e => JsonNode.DeepEquals(c, e))).Select(Key)
            .Concat(expected.Where(e => !copy.Any(c => JsonNode.DeepEquals(c, e))).Select(Key))
            .Distinct(StringComparer.Ordinal).ToList();
        return changed.Count == 0 ? "order" : "entries " + string.Join(", ", changed.Take(10)) + (changed.Count > 10 ? ", ..." : "");
    }

    private static Dictionary<string, string> ReadSettings(string path)
    {
        var values = new Dictionary<string, string>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            foreach (var key in HmiFilesRegistry.ConfigKeys)
                if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    values[key] = value.GetString()!;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return values;
    }

    private static string Describe(HmiFileClass c) => c switch
    {
        HmiFileClass.Page => "page",
        HmiFileClass.Script => "script",
        HmiFileClass.Resource => "style/theme/localization",
        HmiFileClass.DependentJson => "dependent JSON",
        _ => "other",
    };

    private static string Short(string? hash) => hash is null ? "none" : hash.Length > 12 ? hash[..12] : hash;
}
