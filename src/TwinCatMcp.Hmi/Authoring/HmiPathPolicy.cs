namespace TwinCatMcp.Hmi.Authoring;

/// <summary>What a write tool is allowed to touch: kinds of files the MCP authors, and files it never writes.</summary>
public enum HmiFileClass
{
    /// <summary>.view, .content, .usercontrol: parsed and edited as markup.</summary>
    Page,

    /// <summary>.ts, .js: code; written whole.</summary>
    Script,

    /// <summary>.css, .theme, .localization: written whole.</summary>
    Resource,

    /// <summary>.usercontrol.json, .function.json: the JSON that belongs to a user control or function.</summary>
    DependentJson,

    /// <summary>Anything else: not written by the text tools.</summary>
    Other,
}

/// <summary>A project-relative path that passed <see cref="HmiPathPolicy.Resolve"/>.</summary>
/// <param name="Url">Forward slashes, as tchmiconfig and the server spell it ("Pages/Motors.content").</param>
/// <param name="FullPath">The file under the project folder.</param>
public sealed record HmiProjectPath(string Url, string FullPath, HmiFileClass Class)
{
    /// <summary>The .hmiproj / IDE spelling ("Pages\Motors.content").</summary>
    public string Include => HmiPaths.ToInclude(Url);
}

/// <summary>
/// Path validation for every HMI write: the path must be relative, stay inside the project folder (no '..', no
/// drive, no link that leads out), and must not be one of the files the MCP never writes.
/// <para>
/// Never written in any mode: <c>Server/**</c> (server configuration with keys and passwords), <c>engineering.html</c>,
/// <c>liveview_*.html</c>, <c>bin</c>, <c>obj</c>, <c>Packages</c>, <c>packages.config</c>,
/// <c>tchmipublish.config.json</c> and <c>tchmi.framework.Schema.json</c>, plus the server working folders and IDE
/// backups the read tools skip. In Ide mode the IDE owns the registries, so <c>tchmiconfig.json</c>,
/// <c>tsconfig*.json</c>, the <c>.hmiproj</c> (and <c>.hmiproj.user</c>) and <c>tchmi.project.Schema.json</c> are
/// refused too: they change only through IDE API calls.
/// </para>
/// </summary>
public static class HmiPathPolicy
{
    private static readonly string[] NeverWrittenFileNames =
    [
        "engineering.html", "packages.config", "tchmipublish.config.json", "tchmi.framework.Schema.json",
    ];

    private static readonly string[] NeverWrittenFolders = ["bin", "obj", "Packages", "packages", "node_modules", ".engineering_servers", ".vs", ".git", "Server_1.10_backup"];

    private static readonly string[] IdeOwnedFileNames = ["tchmiconfig.json", "tchmi.project.Schema.json"];

    /// <summary>
    /// Normalises a project-relative path and checks it is inside <paramref name="projectDirectory"/>. Throws
    /// <see cref="ArgumentException"/> with the reason for an absolute path, '..', '.', an empty segment, a drive or
    /// stream (':'), wildcard or control characters, or a path that leaves the folder through a junction.
    /// </summary>
    public static HmiProjectPath Resolve(string projectDirectory, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("The path is empty; pass a project-relative path such as 'Pages/Motors.content'.");
        var trimmed = path.Trim();
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('/') || trimmed.StartsWith('\\'))
            throw new ArgumentException($"'{path}' is absolute; pass a path relative to the HMI project folder, e.g. 'Pages/Motors.content'.");
        var url = HmiPaths.ToUrl(trimmed);
        var segments = url.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new ArgumentException($"'{path}' has an empty, '.' or '..' segment; pass a plain project-relative path.");
            if (segment.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 || segment.Any(char.IsControl))
                throw new ArgumentException($"'{path}' contains a character that is not allowed in a project path.");
            if (segment != segment.Trim() || segment.EndsWith('.'))
                throw new ArgumentException($"'{path}' has a segment with leading or trailing spaces or a trailing dot.");
        }

        RefuseShortNames(projectDirectory, segments, path);
        var full = HmiPaths.FullPath(projectDirectory, url);
        // A folder on the way that is a junction or symbolic link would put the file outside the project.
        if (IsBehindLink(projectDirectory, full))
            throw new ArgumentException($"'{url}' lies behind a junction or symbolic link inside the project; it is not written.");
        return new HmiProjectPath(url, full, Classify(url));
    }

    /// <summary>
    /// An existing file or folder named by its 8.3 short name ("NODE_M~1" for node_modules) would get around the
    /// never-written folder list and would not match the IDE's spelling of the file: such a path is refused with the
    /// long name to use. A new name with '~' that does not exist yet is taken literally.
    /// </summary>
    private static void RefuseShortNames(string projectDirectory, string[] segments, string path)
    {
        var current = projectDirectory;
        foreach (var segment in segments)
        {
            var next = Path.Combine(current, segment);
            if (!File.Exists(next) && !Directory.Exists(next))
                return;
            if (segment.Contains('~') && Project.HmiPathIdentity.TryGetFinalPath(next, out var final)
                && Path.GetFileName(Path.TrimEndingDirectorySeparator(final)) is { Length: > 0 } real
                && !real.Equals(segment, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'{path}' names '{real}' by its short name '{segment}'; pass the long name.");
            current = next;
        }
    }

    /// <summary>The file or an existing folder between it and the project folder is a reparse point. Parts that do
    /// not exist yet (a new file in a new folder) are skipped, not treated as the end of the check.</summary>
    private static bool IsBehindLink(string projectDirectory, string full)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        for (var current = full; current.Length > root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase);
             current = Path.GetDirectoryName(current) ?? "")
        {
            try
            {
                if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    /// <summary>Why the MCP must not write <paramref name="url"/>, or null when it may.</summary>
    /// <param name="ideMode">True in Ide mode, where the registries belong to the IDE.</param>
    public static string? WriteRefusal(string url, bool ideMode)
    {
        var segments = HmiPaths.ToUrl(url).Split('/');
        var name = segments[^1];
        if (segments.Length > 1 && segments[0].Equals("Server", StringComparison.OrdinalIgnoreCase))
            return $"'{url}' is under Server/, the HMI server configuration (keys, passwords, extension settings); the MCP never writes it.";
        if (name.Equals("Server", StringComparison.OrdinalIgnoreCase) && segments.Length == 1)
            return "'Server' is the HMI server configuration folder; the MCP never writes it.";
        foreach (var folder in segments.Take(segments.Length - 1))
        {
            if (NeverWrittenFolders.Any(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase)) || folder.StartsWith("backup_", StringComparison.OrdinalIgnoreCase))
                return $"'{url}' is inside '{folder}' (build output, packages, server working folder or IDE backup); the MCP never writes there.";
        }
        if (NeverWrittenFileNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return $"'{name}' is generated or managed by TE2000 and NuGet; the MCP never writes it.";
        if (name.StartsWith("liveview_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            return $"'{name}' is a live-view page the IDE generates; the MCP never writes it.";
        if (ideMode)
        {
            if (IdeOwnedFileNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return $"'{name}' is owned by the IDE while the project is open in XAE: change it through the IDE (create_hmi_item, set_hmi_project_config), never by writing the file.";
            if (name.StartsWith("tsconfig", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return $"'{name}' is maintained by the IDE (it lists the project's TypeScript files); the MCP does not write it in Ide mode.";
            if (name.EndsWith(".hmiproj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".hmiproj.user", StringComparison.OrdinalIgnoreCase))
                return $"'{name}' is the project file, written by the IDE on save; the MCP does not write it in Ide mode.";
        }
        return null;
    }

    public static HmiFileClass Classify(string url)
    {
        var name = url.ToLowerInvariant();
        if (name.EndsWith(".usercontrol.json") || name.EndsWith(".function.json"))
            return HmiFileClass.DependentJson;
        if (Analysis.HmiWorkspace.IsPage(name))
            return HmiFileClass.Page;
        if (name.EndsWith(".ts") || name.EndsWith(".js"))
            return name.EndsWith(".d.ts") ? HmiFileClass.Other : HmiFileClass.Script;
        if (name.EndsWith(".css") || name.EndsWith(".theme") || name.EndsWith(".localization"))
            return HmiFileClass.Resource;
        return HmiFileClass.Other;
    }
}
