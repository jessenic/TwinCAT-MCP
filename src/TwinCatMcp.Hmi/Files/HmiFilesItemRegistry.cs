using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Hmi.Files;

/// <summary>
/// The registry side of Files mode for scripts and for deleting, renaming and moving items: what TE2000 writes into
/// the .hmiproj, Properties/tchmiconfig.json, tsconfig.json and tsconfig.tpl.json when it adds a function or
/// code-behind (staged AddExistingItem_2), deletes an item (DeleteChild plus the registry resync), renames one
/// (ITcHmiItem.Name) or moves one (AddExistingItem_2 plus DeleteChild). Reproduced as span edits from IDE output
/// captured on a scratch copy (docs/HMI.md "Registries: what the IDE writes"):
/// <list type="bullet">
/// <item>.hmiproj: items go where MSBuild's AddItem puts them (<see cref="HmiProjectFileText"/>); a script's
/// .function.json is a Content item with SubType and <c>DependentUpon</c> of the .ts; a rename or move removes the old
/// element and adds the new one in sorted position (metadata kept, DependentUpon renamed); a folder new to the project
/// gets a Folder item; deleting a file leaves its folder's Folder item, deleting a folder removes it and every item
/// under it.</item>
/// <item>tchmiconfig.json: <c>userFunctions</c> ({url} of the .js), <c>views</c>, <c>content</c> and
/// <c>userControls</c> stay in url order (a renamed entry moves to its sorted place, keeping its other fields);
/// <c>dependencyFiles</c> ({name, description, type}) gets a new script at the end and a renamed or moved one keeps
/// its place with the new name.</item>
/// <item>tsconfig.json and tsconfig.tpl.json: <c>files</c> gets a new .ts at the end; a renamed or moved .ts is
/// removed and appended with its new path.</item>
/// </list>
/// </summary>
public static class HmiFilesItemRegistry
{
    public static readonly IReadOnlyList<string> TsconfigUrls = ["tsconfig.json", "tsconfig.tpl.json"];

    /// <summary>The tchmiconfig.json arrays whose entries are {url, …} objects kept in url order.</summary>
    private static readonly string[] UrlLists = ["views", "content", "userControls", "userFunctions"];

    /// <summary>
    /// The registries after adding a function (<paramref name="functionJsonUrl"/> given) or code-behind script:
    /// .hmiproj items (and Folder items for new folders), the userFunctions entry (functions only), the
    /// dependencyFiles entry and the tsconfig files entry (TypeScript only).
    /// </summary>
    /// <param name="scriptUrl">The script, e.g. "Functions/FormatSpeed.ts".</param>
    /// <param name="outputUrl">The .js the runtime loads, e.g. "Functions/FormatSpeed.js".</param>
    /// <param name="dependencyType">"JavaScript" or "EsModule".</param>
    /// <exception cref="FormatException">A registry file cannot be parsed or lacks the array to add to.</exception>
    public static IReadOnlyList<HmiPlannedFile> PlanScript(string projectDirectory, string hmiprojPath, string scriptUrl, string? functionJsonUrl,
        string outputUrl, string dependencyType)
    {
        var hmiproj = HmiFileText.Read(hmiprojPath);
        var project = HmiProjectFileText.Parse(hmiproj.Text);
        var include = HmiPaths.ToInclude(scriptUrl);
        var items = NewFolders(project, include);
        if (functionJsonUrl is not null)
            items.Add(new HmiNewProjectItem("Content", HmiPaths.ToInclude(functionJsonUrl), [new("SubType", "Content"), new("DependentUpon", include)]));
        var metadata = new List<KeyValuePair<string, string>> { new("SubType", "Content") };
        if (dependencyType == "EsModule")
            metadata.Add(new("IncludeAs", "JavascriptModule"));
        items.Add(new HmiNewProjectItem("Content", include, metadata));
        var planned = new List<HmiPlannedFile>
        {
            new(HmiPaths.RelativeUrl(projectDirectory, hmiprojPath), hmiprojPath, hmiproj, project.AddItems(items)),
        };

        var configPath = Path.Combine(projectDirectory, "Properties", "tchmiconfig.json");
        var config = HmiFileText.Read(configPath);
        var text = config.Text;
        if (functionJsonUrl is not null)
            text = InsertSorted(text, "userFunctions", outputUrl, null, new KeyValuePair<string, object?>[] { new("url", outputUrl) });
        var json = HmiJsonText.Parse(text);
        if (json.Find("dependencyFiles") is not HmiJsonArray dependencies)
            throw new FormatException("tchmiconfig.json has no 'dependencyFiles' array; open the project in XAE once to repair it.");
        if (!dependencies.Items.Any(e => string.Equals(Field(e, "name"), outputUrl, StringComparison.OrdinalIgnoreCase)))
            text = HmiJsonText.Apply(text, [json.InsertIntoArray(dependencies, dependencies.Items.Count,
                new KeyValuePair<string, object?>[] { new("name", outputUrl), new("description", ""), new("type", dependencyType) })]);
        planned.Add(new HmiPlannedFile(HmiFilesRegistry.TchmiconfigUrl, configPath, config, text));

        if (scriptUrl.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            foreach (var tsconfig in Tsconfigs(projectDirectory))
                planned.Add(tsconfig with { NewText = AppendFile(tsconfig.NewText, scriptUrl) });
        return planned;
    }

    /// <summary>
    /// The registries without the given files (and, with <paramref name="folderUrl"/>, without the folder and
    /// everything under it): .hmiproj items, tchmiconfig entries (a .ts also by its .js) and tsconfig files entries.
    /// </summary>
    public static IReadOnlyList<HmiPlannedFile> PlanRemove(string projectDirectory, string hmiprojPath, IReadOnlyList<string> fileUrls, string? folderUrl = null)
    {
        var urls = WithOutputs(fileUrls);
        var folder = folderUrl is null ? null : HmiPaths.ToUrl(folderUrl).TrimEnd('/');
        bool Gone(string? url)
        {
            if (url is null)
                return false;
            url = HmiPaths.ToUrl(url).TrimStart('/');
            return urls.Contains(url)
                   || (folder is not null && (url.TrimEnd('/').Equals(folder, StringComparison.OrdinalIgnoreCase)
                                              || url.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)));
        }

        var hmiproj = HmiFileText.Read(hmiprojPath);
        var project = HmiProjectFileText.Parse(hmiproj.Text);
        var planned = new List<HmiPlannedFile>
        {
            new(HmiPaths.RelativeUrl(projectDirectory, hmiprojPath), hmiprojPath, hmiproj, project.RemoveItems(e => Gone(e.Include))),
        };

        var configPath = Path.Combine(projectDirectory, "Properties", "tchmiconfig.json");
        var config = HmiFileText.Read(configPath);
        var text = config.Text;
        foreach (var key in UrlLists)
            text = RemoveWhere(text, key, e => Gone(Field(e, "url")));
        text = RemoveWhere(text, "dependencyFiles", e => Gone(Field(e, "name")));
        planned.Add(new HmiPlannedFile(HmiFilesRegistry.TchmiconfigUrl, configPath, config, text));

        foreach (var tsconfig in Tsconfigs(projectDirectory))
            planned.Add(tsconfig with { NewText = RemoveWhere(tsconfig.NewText, "files", e => Gone((e as HmiJsonScalar)?.StringValue)) });
        return planned;
    }

    /// <summary>
    /// The registries after renaming or moving files (<paramref name="moves"/>: old url, new url; a .ts also moves
    /// its .js registration), with the startup view and login page changed when given. <paramref name="inPlace"/>:
    /// the IDE's in-place rename (ITcHmiItem.Name), which renames the .hmiproj elements where they are; otherwise
    /// (a move: AddExistingItem_2 plus DeleteChild) the elements are removed and added again in sorted place.
    /// </summary>
    public static IReadOnlyList<HmiPlannedFile> PlanRename(string projectDirectory, string hmiprojPath, IReadOnlyList<(string Old, string New)> moves,
        string? startupView = null, string? loginPage = null, bool inPlace = false)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldUrl, newUrl) in moves)
        {
            map[HmiPaths.ToUrl(oldUrl)] = HmiPaths.ToUrl(newUrl);
            if (IsTypeScript(oldUrl) && IsTypeScript(newUrl))
                map[oldUrl[..^3] + ".js"] = newUrl[..^3] + ".js";
        }
        string? Mapped(string? url) => url is not null && map.TryGetValue(HmiPaths.ToUrl(url).TrimStart('/'), out var to) ? to : null;

        // .hmiproj: renamed in place, or the old elements removed and added back under their new Include in sorted place.
        var hmiproj = HmiFileText.Read(hmiprojPath);
        var project = HmiProjectFileText.Parse(hmiproj.Text);
        var added = new List<HmiNewProjectItem>();
        foreach (var (oldUrl, newUrl) in moves)
            foreach (var folder in NewFolders(project, HmiPaths.ToInclude(newUrl)))
                if (!added.Any(a => HmiProjectFileText.SameInclude(a.Include, folder.Include)))
                    added.Add(folder);
        var moved = project.Items.Where(e => Mapped(e.Include) is not null).ToList();
        // Main items before their dependents, as the IDE adds them.
        foreach (var element in moved.OrderBy(e => project.Metadata(e).Any(m => m.Key == "DependentUpon") ? 1 : 0))
        {
            var metadata = project.Metadata(element)
                .Select(m => m.Key == "DependentUpon" && Mapped(m.Value) is { } dependentUpon ? new KeyValuePair<string, string>(m.Key, HmiPaths.ToInclude(dependentUpon)) : m)
                .ToList();
            added.Add(new HmiNewProjectItem(element.ItemType, HmiPaths.ToInclude(Mapped(element.Include)!), metadata));
        }
        var removed = HmiProjectFileText.Parse(project.RemoveItems(e => Mapped(e.Include) is not null));
        var planned = new List<HmiPlannedFile>
        {
            new(HmiPaths.RelativeUrl(projectDirectory, hmiprojPath), hmiprojPath, hmiproj,
                inPlace ? project.RenameItemsInPlace(include => Mapped(include) is { } to ? HmiPaths.ToInclude(to) : null) : removed.AddItems(added)),
        };

        // tchmiconfig.json: url lists re-sorted with the entry's own text; dependencyFiles renamed in place.
        var configPath = Path.Combine(projectDirectory, "Properties", "tchmiconfig.json");
        var config = HmiFileText.Read(configPath);
        var text = config.Text;
        foreach (var key in UrlLists)
        {
            var json = HmiJsonText.Parse(text);
            if (json.Find(key) is not HmiJsonArray array)
                continue;
            var entries = array.Items.Where(e => Mapped(Field(e, "url")) is not null)
                .Select(e => (Url: Mapped(Field(e, "url"))!, Raw: RenameField(json, e, "url", Mapped(Field(e, "url"))!)))
                .ToList();
            if (entries.Count == 0)
                continue;
            text = RemoveWhere(text, key, e => Mapped(Field(e, "url")) is not null);
            foreach (var (url, raw) in entries)
                text = InsertSorted(text, key, url, raw, null);
        }
        {
            var json = HmiJsonText.Parse(text);
            if (json.Find("dependencyFiles") is HmiJsonArray dependencies)
            {
                var edits = dependencies.Items.OfType<HmiJsonObject>()
                    .Where(e => Mapped(Field(e, "name")) is not null)
                    .Select(e => HmiJsonText.Replace(e["name"]!, HmiJsonText.Quote(Mapped(Field(e, "name"))!)))
                    .ToList();
                if (edits.Count > 0)
                    text = HmiJsonText.Apply(text, edits);
            }
        }
        var settings = new Dictionary<string, string>();
        if (startupView is not null)
            settings["startupView"] = startupView;
        if (loginPage is not null)
            settings["loginPage"] = loginPage;
        if (settings.Count > 0)
            text = HmiFilesRegistry.SetConfigValues(text, settings);
        planned.Add(new HmiPlannedFile(HmiFilesRegistry.TchmiconfigUrl, configPath, config, text));

        // tsconfig files: the old path removed, the new one appended.
        var renamedScripts = moves.Where(m => IsTypeScript(m.Old) && IsTypeScript(m.New)).ToList();
        if (renamedScripts.Count > 0)
            foreach (var tsconfig in Tsconfigs(projectDirectory))
            {
                var files = HmiJsonText.Parse(tsconfig.NewText).Find("files") as HmiJsonArray;
                var listed = renamedScripts.Where(m => files?.Items.Any(e => Same((e as HmiJsonScalar)?.StringValue, m.Old)) == true).ToList();
                var next = RemoveWhere(tsconfig.NewText, "files", e => listed.Any(m => Same((e as HmiJsonScalar)?.StringValue, m.Old)));
                foreach (var (_, newUrl) in listed)
                    next = AppendFile(next, HmiPaths.ToUrl(newUrl));
                planned.Add(tsconfig with { NewText = next });
            }
        return planned;
    }

    // --- helpers ---------------------------------------------------------------------------------------------

    private static bool IsTypeScript(string url) => url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !url.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase);

    private static bool Same(string? a, string b) => a is not null && HmiPaths.ToUrl(a).TrimStart('/').Equals(HmiPaths.ToUrl(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>The urls, plus the .js each TypeScript file registers as.</summary>
    private static HashSet<string> WithOutputs(IEnumerable<string> urls)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls.Select(u => HmiPaths.ToUrl(u).TrimStart('/')))
        {
            set.Add(url);
            if (IsTypeScript(url))
                set.Add(url[..^3] + ".js");
        }
        return set;
    }

    /// <summary>Folder items for the folders of <paramref name="include"/> that the project does not know yet.</summary>
    private static List<HmiNewProjectItem> NewFolders(HmiProjectFileText project, string include)
    {
        var items = new List<HmiNewProjectItem>();
        var segments = include.Split('\\');
        for (var i = 1; i < segments.Length; i++)
        {
            var folder = string.Join('\\', segments.Take(i)) + "\\";
            if (!project.HasFolder(folder))
                items.Add(new HmiNewProjectItem("Folder", folder, []));
        }
        return items;
    }

    private static string? Field(HmiJsonNode node, string name) => node is HmiJsonObject o && o[name] is HmiJsonScalar { StringValue: { } value } ? value : null;

    /// <summary>The element's text with one string field replaced.</summary>
    private static string RenameField(HmiJsonText json, HmiJsonNode element, string name, string value)
    {
        var raw = json.Text[element.Start..element.End];
        var field = ((HmiJsonObject)element)[name]!;
        return raw[..(field.Start - element.Start)] + HmiJsonText.Quote(value) + raw[(field.End - element.Start)..];
    }

    /// <summary>Inserts an element (its text) into a url-ordered array before the first entry whose url sorts after it.</summary>
    private static string InsertSorted(string text, string key, string url, string? raw, object? value)
    {
        var json = HmiJsonText.Parse(text);
        if (json.Find(key) is not HmiJsonArray array)
            throw new FormatException($"tchmiconfig.json has no '{key}' array; open the project in XAE once to repair it.");
        if (array.Items.Any(e => string.Equals(Field(e, "url"), url, StringComparison.OrdinalIgnoreCase)))
            return text;
        var index = array.Items.FindIndex(e => Field(e, "url") is { } other && string.Compare(url, other, StringComparison.OrdinalIgnoreCase) < 0);
        var at = index < 0 ? array.Items.Count : index;
        return HmiJsonText.Apply(text, [raw is null ? json.InsertIntoArray(array, at, value) : json.InsertRawIntoArray(array, at, raw)]);
    }

    /// <summary>Removes the array elements <paramref name="remove"/> selects, one at a time (each edit on fresh offsets).</summary>
    private static string RemoveWhere(string text, string key, Func<HmiJsonNode, bool> remove)
    {
        while (true)
        {
            var json = HmiJsonText.Parse(text);
            if (json.Find(key) is not HmiJsonArray array)
                return text;
            var index = array.Items.FindIndex(e => remove(e));
            if (index < 0)
                return text;
            text = HmiJsonText.Apply(text, [HmiJsonText.RemoveFromArray(array, index)]);
        }
    }

    /// <summary>tsconfig "files" with <paramref name="scriptUrl"/> appended (unchanged when listed); the array is added at the end of the root when missing.</summary>
    private static string AppendFile(string text, string scriptUrl)
    {
        var json = HmiJsonText.Parse(text);
        if (json.Find("files") is HmiJsonArray files)
        {
            if (files.Items.Any(e => Same((e as HmiJsonScalar)?.StringValue, scriptUrl)))
                return text;
            return HmiJsonText.Apply(text, [json.InsertIntoArray(files, files.Items.Count, scriptUrl)]);
        }
        if (json.Root is not HmiJsonObject root)
            throw new FormatException("tsconfig is not a JSON object.");
        var nl = json.NewLine;
        var unit = json.IndentUnit;
        var anchor = root.Members.Count > 0 ? root.Members[^1].Value.End : root.Start + 1;
        return HmiJsonText.Apply(text, [(anchor, 0, (root.Members.Count > 0 ? "," : "") + nl + unit + "\"files\": " + HmiJsonText.Render(new[] { scriptUrl }, 1, unit, nl))]);
    }

    /// <summary>The project's tsconfig files that exist, unchanged (NewText = current text).</summary>
    private static IEnumerable<HmiPlannedFile> Tsconfigs(string projectDirectory)
    {
        foreach (var url in TsconfigUrls)
        {
            var path = Path.Combine(projectDirectory, url);
            if (!File.Exists(path))
                continue;
            var file = HmiFileText.Read(path);
            yield return new HmiPlannedFile(url, path, file, file.Text);
        }
    }
}
