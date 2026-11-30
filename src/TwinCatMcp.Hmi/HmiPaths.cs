namespace TwinCatMcp.Hmi;

/// <summary>
/// Path conventions shared by everything that reads a TwinCAT HMI project. A project item has three spellings:
/// the file system path, the .hmiproj Include (backslashes, relative to the project folder) and the URL that
/// tchmiconfig.json and the engineering server use (forward slashes, e.g. "Pages/Overview.content").
/// </summary>
public static class HmiPaths
{
    /// <summary>Folders under a project or solution that never hold project sources.</summary>
    public static readonly IReadOnlySet<string> IgnoredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "Packages", "packages", "node_modules", ".engineering_servers", ".vs", ".git", "Server_1.10_backup",
    };

    /// <summary>True for build output, packages, server working folders and the IDE's backup_* folders.</summary>
    public static bool IsIgnoredDirectory(string name)
        => IgnoredDirectories.Contains(name) || name.StartsWith("backup_", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Pages\Overview.content" or "Pages/Overview.content" -> "Pages/Overview.content".</summary>
    public static string ToUrl(string relativePath) => relativePath.Replace('\\', '/').TrimStart('/');

    /// <summary>"Pages/Overview.content" -> "Pages\Overview.content" (the .hmiproj spelling).</summary>
    public static string ToInclude(string relativePath) => relativePath.Replace('/', '\\').TrimStart('\\');

    /// <summary>Project-relative URL of a file inside the project folder; throws for a file outside it.</summary>
    public static string RelativeUrl(string projectDirectory, string fullPath)
    {
        var relative = Path.GetRelativePath(projectDirectory, fullPath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new ArgumentException($"'{fullPath}' is not inside the HMI project '{projectDirectory}'.");
        return ToUrl(relative);
    }

    /// <summary>Full path of a project-relative path or URL; rejects rooted paths and '..' escapes.</summary>
    public static string FullPath(string projectDirectory, string relativePathOrUrl)
    {
        if (Path.IsPathRooted(relativePathOrUrl))
            throw new ArgumentException($"'{relativePathOrUrl}' must be relative to the HMI project.");
        var full = Path.GetFullPath(Path.Combine(projectDirectory, ToInclude(relativePathOrUrl)));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"'{relativePathOrUrl}' points outside the HMI project.");
        return full;
    }
}
