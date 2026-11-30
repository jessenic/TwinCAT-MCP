using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Hmi.Files;

/// <summary>A file a Files-mode change writes: its text now (null for a new file) and the text it gets.</summary>
/// <param name="Url">Project-relative, forward slashes ("Properties/tchmiconfig.json", "HMI.hmiproj").</param>
/// <param name="Original">The file as read (encoding, BOM, hash); null for a new file.</param>
public sealed record HmiPlannedFile(string Url, string FullPath, HmiFileText? Original, string NewText)
{
    public string? Before => Original?.Text;
    public bool IsNew => Original is null;
    public bool Changes => Original is null || Original.Text != NewText;

    /// <summary>The bytes to write: the file's own encoding and BOM, or UTF-8 without BOM for a new file.</summary>
    public byte[] Encode() => (Original ?? HmiFileText.ForNewFile(NewText)).Encode(NewText);
}

/// <summary>
/// The registry side of Files mode: what TE2000 writes into the .hmiproj and Properties/tchmiconfig.json when an
/// item is added, and what ChangeStartupView/ChangeTheme/ChangeLoginPage write into tchmiconfig.json, reproduced as
/// span edits so the IDE's next load re-serializes the files to the same bytes (verified against IDE output,
/// docs/HMI.md "Registries: what the IDE writes"):
/// <list type="bullet">
/// <item>.hmiproj: a <c>Content</c> item with <c>&lt;SubType&gt;Content&lt;/SubType&gt;</c> per page file (a
/// .usercontrol.json also gets <c>&lt;DependentUpon&gt;</c> with its .usercontrol's Include), and a
/// <c>&lt;Folder Include="X\" /&gt;</c> (trailing backslash) for each folder that is new to the project, each inserted
/// where MSBuild's AddItem puts it (see <see cref="HmiProjectFileText"/>);</item>
/// <item>tchmiconfig.json: an entry in <c>views</c> ({url, preload, keepAlive, preloadBindings}), <c>content</c>
/// ({url, preload, keepAlive, loadSync, preloadBindings}) or <c>userControls</c> ({url}) before the first entry
/// whose url sorts after it (ordinal, ignoring case), else at the end; two-space indent, the file's line breaks;</item>
/// <item>tchmi.project.Schema.json is not written: the IDE regenerates it when it loads the project.</item>
/// </list>
/// </summary>
public static class HmiFilesRegistry
{
    public const string TchmiconfigUrl = "Properties/tchmiconfig.json";

    /// <summary>The tchmiconfig.json array a kind is registered in.</summary>
    public static string RegistryKey(HmiNewItemKind kind) => kind switch
    {
        HmiNewItemKind.View => "views",
        HmiNewItemKind.Content => "content",
        _ => "userControls",
    };

    /// <summary>The tchmiconfig.json entry TE2000 writes for a new item.</summary>
    public static IReadOnlyList<KeyValuePair<string, object?>> RegistryEntry(HmiNewItemKind kind, string url) => kind switch
    {
        HmiNewItemKind.View =>
        [
            new("url", url), new("preload", false), new("keepAlive", false), new("preloadBindings", false),
        ],
        HmiNewItemKind.Content =>
        [
            new("url", url), new("preload", false), new("keepAlive", false), new("loadSync", false), new("preloadBindings", false),
        ],
        _ => [new("url", url)],
    };

    /// <summary>
    /// The .hmiproj and tchmiconfig.json texts after registering <paramref name="pageUrl"/> (and, for a user
    /// control, its .usercontrol.json). Entries that already exist are left alone, so a file that is already
    /// registered comes back unchanged.
    /// </summary>
    /// <exception cref="FormatException">A registry file cannot be parsed, or tchmiconfig.json has no array for the kind.</exception>
    public static IReadOnlyList<HmiPlannedFile> PlanCreate(string projectDirectory, string hmiprojPath, HmiNewItemKind kind, string pageUrl)
    {
        var hmiproj = HmiFileText.Read(hmiprojPath);
        var newProject = AddProjectItems(hmiproj.Text, kind, pageUrl);

        var configPath = Path.Combine(projectDirectory, "Properties", "tchmiconfig.json");
        var config = HmiFileText.Read(configPath);
        var newConfig = AddRegistryEntry(config.Text, kind, pageUrl);

        return
        [
            new HmiPlannedFile(HmiPaths.RelativeUrl(projectDirectory, hmiprojPath), hmiprojPath, hmiproj, newProject),
            new HmiPlannedFile(TchmiconfigUrl, configPath, config, newConfig),
        ];
    }

    /// <summary>The .hmiproj text with the items TE2000 adds for a new page (unchanged when they are listed already).</summary>
    /// <exception cref="FormatException">The .hmiproj cannot be parsed.</exception>
    public static string AddProjectItems(string hmiprojText, HmiNewItemKind kind, string pageUrl)
    {
        var include = HmiPaths.ToInclude(pageUrl);
        var project = HmiProjectFileText.Parse(hmiprojText);

        var items = new List<HmiNewProjectItem>();
        var segments = include.Split('\\');
        for (var i = 1; i < segments.Length; i++)
        {
            var folder = string.Join('\\', segments.Take(i)) + "\\";
            if (!project.HasFolder(folder) && !items.Any(n => HmiProjectFileText.SameInclude(n.Include, folder)))
                items.Add(new HmiNewProjectItem("Folder", folder, []));
        }
        items.Add(new HmiNewProjectItem("Content", include, [new("SubType", "Content")]));
        if (kind == HmiNewItemKind.UserControl)
            items.Add(new HmiNewProjectItem("Content", include + ".json", [new("SubType", "Content"), new("DependentUpon", include)]));
        return project.AddItems(items);
    }

    /// <summary>tchmiconfig.json text with the kind's entry for <paramref name="url"/> added (unchanged when present).</summary>
    public static string AddRegistryEntry(string configText, HmiNewItemKind kind, string url)
    {
        var json = HmiJsonText.Parse(configText);
        var key = RegistryKey(kind);
        if (json.Find(key) is not HmiJsonArray array)
            throw new FormatException($"tchmiconfig.json has no '{key}' array; open the project in XAE once to repair it.");
        static string? UrlOf(HmiJsonNode node) => node is HmiJsonObject o && o["url"] is HmiJsonScalar { StringValue: { } u } ? u : null;
        if (array.Items.Any(e => string.Equals(UrlOf(e), url, StringComparison.OrdinalIgnoreCase)))
            return configText;
        var index = array.Items.FindIndex(e => UrlOf(e) is { } other && string.Compare(url, other, StringComparison.OrdinalIgnoreCase) < 0);
        if (index < 0)
            index = array.Items.Count;
        return HmiJsonText.Apply(configText, [json.InsertIntoArray(array, index, RegistryEntry(kind, url))]);
    }

    /// <summary>
    /// The root control id TE2000 gives a new view or content: its name, or "&lt;name&gt;_1", "&lt;name&gt;_2" … when a
    /// control of another view or content already has that id (ids compared case-sensitively, as the framework does).
    /// </summary>
    public static string UniqueRootId(string name, IReadOnlySet<string> takenIds)
    {
        if (!takenIds.Contains(name))
            return name;
        for (var n = 1; ; n++)
            if (!takenIds.Contains($"{name}_{n}"))
                return $"{name}_{n}";
    }

    /// <summary>The settings Files mode changes in tchmiconfig.json (the keys the IDE's Change* calls write).</summary>
    public static readonly IReadOnlyList<string> ConfigKeys = ["startupView", "activeTheme", "loginPage"];

    /// <summary>
    /// tchmiconfig.json text with top-level string settings replaced (<see cref="ConfigKeys"/>). A key the file does
    /// not have yet is added at the end of the root object.
    /// </summary>
    public static string SetConfigValues(string configText, IReadOnlyDictionary<string, string> values)
    {
        var json = HmiJsonText.Parse(configText);
        if (json.Root is not HmiJsonObject root)
            throw new FormatException("tchmiconfig.json is not a JSON object.");
        var edits = new List<(int, int, string)>();
        var missing = new List<KeyValuePair<string, object?>>();
        foreach (var (key, value) in values)
        {
            if (!ConfigKeys.Contains(key))
                throw new ArgumentException($"'{key}' is not a setting Files mode writes ({string.Join(", ", ConfigKeys)}).");
            if (root[key] is { } node)
            {
                var raw = HmiJsonText.Quote(value);
                if (node is not HmiJsonScalar scalar || scalar.Raw != raw)
                    edits.Add(HmiJsonText.Replace(node, raw));
            }
            else
            {
                missing.Add(new(key, value));
            }
        }
        if (missing.Count > 0)
        {
            var nl = json.NewLine;
            var unit = json.IndentUnit;
            var anchor = root.Members.Count > 0 ? root.Members[^1].Value.End : root.Start + 1;
            var text = string.Concat(missing.Select(m => (root.Members.Count > 0 || m.Key != missing[0].Key ? "," : "") + nl + unit +
                                                         HmiJsonText.Quote(m.Key) + ": " + HmiJsonText.Render(m.Value, 1, unit, nl)));
            edits.Add((anchor, 0, text));
        }
        return edits.Count == 0 ? configText : HmiJsonText.Apply(configText, edits);
    }
}
