using System.Xml.Linq;

namespace TwinCatMcp.Hmi.Catalog;

/// <summary>One &lt;package&gt; line of an HMI project's packages.config and where NuGet restored it.</summary>
/// <param name="Directory">The restored package folder (Packages\&lt;Id&gt;.&lt;Version&gt;), or null when not restored.</param>
/// <param name="RuntimePath">
/// runtimes\native1.12-tchmi inside the package: the web content (Manifest.json, controls, functions, schemas) the
/// HMI server serves. Null for packages without one (server, TypeScript) and for packages that are not restored.
/// </param>
public sealed record HmiPackage(
    string Id,
    string Version,
    string? TargetFramework,
    bool DevelopmentDependency,
    bool Restored,
    string? Directory,
    string? RuntimePath);

/// <summary>The packages an HMI project pins and their restore state.</summary>
/// <param name="PackagesConfigPath">Null when the project has no packages.config (a 1.10 project or a broken copy).</param>
/// <param name="PackagesFolder">The solution Packages folder NuGet restores into, or null when none was found.</param>
/// <param name="FrameworkVersion">Version of Beckhoff.TwinCAT.HMI.Framework, which decides the control generation.</param>
/// <param name="Error">Why packages.config could not be read, if it could not; the list is then empty.</param>
public sealed record HmiPackageSet(
    string ProjectDirectory,
    string? PackagesConfigPath,
    string? PackagesFolder,
    IReadOnlyList<HmiPackage> Packages,
    string? FrameworkVersion,
    string? Error)
{
    /// <summary>True when any pinned package is missing from the Packages folder (a fresh clone: Packages is git-ignored).</summary>
    public bool RestoreNeeded => Packages.Any(p => !p.Restored);

    public HmiPackage? Find(string id) => Packages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Reads packages.config and locates the restored packages. The control catalog must come from exactly these
/// versions: a solution's Packages folder often holds several versions of the same package (old ones are never
/// cleaned up), and the attributes a page may use depend on the pinned one.
/// </summary>
public static class HmiPackages
{
    public const string FrameworkId = "Beckhoff.TwinCAT.HMI.Framework";
    public const string ServerEngineeringId = "Beckhoff.TwinCAT.HMI.Server.Engineering";

    /// <summary>The target framework folder every TE2000 client package uses (1.12 and 14.x generations alike).</summary>
    public const string RuntimeFolder = "native1.12-tchmi";

    /// <summary>
    /// Reads the project's packages.config (the folder holding the .hmiproj, or the .hmiproj path itself).
    /// Missing packages are reported as not restored, never as an error, so a fresh clone still gets an answer.
    /// </summary>
    public static HmiPackageSet Read(string projectDirectory)
    {
        projectDirectory = NormalizeProjectDirectory(projectDirectory);
        var configPath = Path.Combine(projectDirectory, "packages.config");
        if (!File.Exists(configPath))
            return new HmiPackageSet(projectDirectory, null, FindPackagesFolder(projectDirectory, []), [], null, null);

        List<(string Id, string Version, string? Tfm, bool Dev)> entries;
        try
        {
            entries = XDocument.Load(configPath).Root?.Elements("package")
                .Select(e => (Id: (string?)e.Attribute("id") ?? "", Version: (string?)e.Attribute("version") ?? "",
                              Tfm: (string?)e.Attribute("targetFramework"),
                              Dev: string.Equals((string?)e.Attribute("developmentDependency"), "true", StringComparison.OrdinalIgnoreCase)))
                .Where(e => e.Id.Length > 0 && e.Version.Length > 0)
                .ToList() ?? [];
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return new HmiPackageSet(projectDirectory, configPath, FindPackagesFolder(projectDirectory, []), [], null, $"packages.config could not be read: {ex.Message}");
        }

        var folder = FindPackagesFolder(projectDirectory, entries.Select(e => (e.Id, e.Version)).ToList());
        var packages = entries.Select(e =>
        {
            var dir = folder is null ? null : Path.Combine(folder, $"{e.Id}.{e.Version}");
            var restored = dir is not null && Directory.Exists(dir);
            var runtime = restored ? Path.Combine(dir!, "runtimes", RuntimeFolder) : null;
            return new HmiPackage(e.Id, e.Version, e.Tfm, e.Dev, restored, restored ? dir : null,
                runtime is not null && Directory.Exists(runtime) ? runtime : null);
        }).ToList();

        return new HmiPackageSet(projectDirectory, configPath, folder, packages,
            packages.FirstOrDefault(p => string.Equals(p.Id, FrameworkId, StringComparison.OrdinalIgnoreCase))?.Version, null);
    }

    /// <summary>Accepts the project folder or the .hmiproj path and returns the full folder path.</summary>
    internal static string NormalizeProjectDirectory(string projectDirectoryOrFile)
    {
        var full = Path.GetFullPath(projectDirectoryOrFile);
        if (File.Exists(full) && string.Equals(Path.GetExtension(full), ".hmiproj", StringComparison.OrdinalIgnoreCase))
            full = Path.GetDirectoryName(full)!;
        return Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>
    /// Finds the Packages folder the way NuGet's packages.config restore does for a project in a solution: it is
    /// next to the .sln, which is the project folder or one of its ancestors. Walking up and taking the first
    /// Packages folder that holds one of the pinned &lt;Id&gt;.&lt;Version&gt; folders survives nested solutions (an HMI
    /// .sln inside a larger repository with its own Packages). With nothing restored yet, the folder next to the
    /// nearest .sln is where a restore will put them; with no .sln either, the nearest existing Packages folder.
    /// </summary>
    private static string? FindPackagesFolder(string projectDirectory, IReadOnlyList<(string Id, string Version)> entries)
    {
        var candidates = new List<string>();
        string? besideSolution = null;
        for (var dir = new DirectoryInfo(projectDirectory); dir is not null; dir = dir.Parent)
        {
            var packages = Path.Combine(dir.FullName, "Packages");
            if (Directory.Exists(packages))
                candidates.Add(packages);
            if (besideSolution is null && (SafeAny(dir, "*.sln") || SafeAny(dir, "*.slnx")))
                besideSolution = packages;
        }

        foreach (var candidate in candidates)
            if (entries.Any(e => Directory.Exists(Path.Combine(candidate, $"{e.Id}.{e.Version}"))))
                return candidate;
        // Ancestors far above the solution can have unrelated Packages folders (%LOCALAPPDATA%\Packages holds Store
        // apps), so the folder next to the solution wins even when it does not exist yet.
        return besideSolution ?? candidates.FirstOrDefault();
    }

    private static bool SafeAny(DirectoryInfo dir, string pattern)
    {
        try { return dir.EnumerateFiles(pattern).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
