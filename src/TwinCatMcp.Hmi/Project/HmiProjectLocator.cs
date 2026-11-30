using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Project;

/// <summary>An HMI project found on disk: its name, .hmiproj, folder and the solution that lists it (if any).</summary>
public sealed record HmiProjectRef(string Name, string HmiprojPath, string Directory, string? SolutionPath);

/// <summary>The result of <see cref="HmiProjectLocator.Search"/>.</summary>
/// <param name="Projects">The projects found, ordered by path.</param>
/// <param name="Capped">True when the folder walk stopped early (folder cap or time budget), or found nothing while
/// folders below the depth limit went unsearched: an empty or short list is then not proof that no (other) project
/// exists; show <paramref name="CapReason"/> and ask for a narrower path.</param>
/// <param name="CapReason">Why the walk stopped, e.g. "stopped after 4 s (9000 folders)".</param>
/// <param name="DirectoriesVisited">Folders the walk looked into (0 for a .sln or .hmiproj).</param>
public sealed record HmiProjectSearch(IReadOnlyList<HmiProjectRef> Projects, bool Capped, string? CapReason, int DirectoriesVisited);

/// <summary>
/// Finds TwinCAT HMI projects from whatever path the agent has at hand: a solution, a .hmiproj, the project folder
/// or a whole repository. HMI projects usually sit one level below the solution (ExampleHmi\HMI\HMI.hmiproj) and
/// the same project can be listed by several solutions, so a directory search walks down (bounded, skipping
/// packages, build output and the IDE's backup_* folders) and the solution is looked up from the project upwards.
/// </summary>
public static class HmiProjectLocator
{
    /// <summary>Solution project type GUID of a TwinCAT HMI project.</summary>
    public const string HmiProjectTypeGuid = "FE7A1B72-C5B7-4D7C-BB7D-76384D4DE8E1";

    // A repository has the HMI a few levels down at most: in the real projects checked the .hmiproj was at most 4
    // levels below it, and a walk of a projects folder to depth 5 already visits ~16 000 folders (PLC sources, IO configs).
    // Deeper trees are package or backup content. The visit cap and the time budget keep a search started at a huge
    // folder (C:\, C:\Windows, a whole repository root) from walking the disk: such calls took 10-16 s before.
    private const int MaxDepth = 4;
    private const int MaxDirectories = 15000;
    private const int SolutionSearchLevels = 3;

    /// <summary>How long a folder search may run before it stops and reports itself capped.</summary>
    public static readonly TimeSpan DefaultSearchBudget = TimeSpan.FromSeconds(4);

    /// <summary>How long an existence check on a network path may take before the path counts as unreachable.</summary>
    public static readonly TimeSpan NetworkProbeTimeout = TimeSpan.FromSeconds(3);

    // Project("{type}") = "Name", "relative\path", "{guid}"
    private static readonly Regex SolutionProject = new(
        @"^Project\(""\{(?<type>[0-9A-Fa-f-]+)\}""\)\s*=\s*""(?<name>[^""]*)""\s*,\s*""(?<path>[^""]*)""",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>
    /// HMI projects for a .sln, a .hmiproj, a project folder or a repository folder, ordered by path. Throws
    /// <see cref="FileNotFoundException"/> when the path does not exist and <see cref="HmiPathUnreachableException"/>
    /// when a network path does not answer in time. A folder search that hit its limits returns what it found; use
    /// <see cref="Search"/> to learn whether it was cut short.
    /// </summary>
    public static IReadOnlyList<HmiProjectRef> Find(string path) => Search(path).Projects;

    /// <summary>
    /// <see cref="Find"/> with the search's completeness: <see cref="HmiProjectSearch.Capped"/> is set when the folder
    /// walk stopped at the folder cap or the time budget, so "no project found" may be wrong and the caller should ask
    /// for a narrower path instead of reporting a confident miss.
    /// </summary>
    /// <param name="path">A .sln, .hmiproj or folder.</param>
    /// <param name="budget">Time limit for a folder walk; <see cref="DefaultSearchBudget"/> when null.</param>
    public static HmiProjectSearch Search(string path, TimeSpan? budget = null)
    {
        var full = Path.GetFullPath(path);
        var (isFile, isDirectory) = Probe(full, path);
        if (isFile)
        {
            if (full.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                return new(FromSolution(full), false, null, 0);
            if (full.EndsWith(".hmiproj", StringComparison.OrdinalIgnoreCase))
                return new([ForProject(full)], false, null, 0);
            throw new ArgumentException($"'{path}' is neither a solution (.sln), an HMI project (.hmiproj) nor a folder.");
        }
        if (!isDirectory)
            throw new FileNotFoundException($"'{path}' does not exist.", full);

        var state = new SearchState();
        SearchDirectory(full, budget ?? DefaultSearchBudget, state);
        // The depth limit is silent otherwise: from C:\ or a user profile a project five levels down is simply not
        // found, and "no project" would read as a confident answer. Only an empty result is flagged, because a
        // repository always has deeper (PLC) folders and a found project is what the caller wanted.
        if (state.CapReason is null && state.Found.Count == 0 && state.DepthLimited)
            state.CapReason = $"no project within {MaxDepth} folder levels; deeper folders were not searched";
        var projects = state.Found
            .Select(ForProject)
            .OrderBy(p => p.HmiprojPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(projects, state.CapReason is not null, state.CapReason, state.Visited);
    }

    /// <summary>The HMI projects a solution lists, by type GUID (or a .hmiproj path for hand-edited solutions).</summary>
    public static IReadOnlyList<HmiProjectRef> FromSolution(string solutionPath)
    {
        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        var result = new List<HmiProjectRef>();
        foreach (var (name, hmiproj) in HmiProjectsIn(solutionPath))
        {
            var full = Path.GetFullPath(Path.Combine(solutionDirectory, hmiproj));
            if (result.Any(r => string.Equals(r.HmiprojPath, full, StringComparison.OrdinalIgnoreCase)))
                continue;
            result.Add(new HmiProjectRef(name, full, Path.GetDirectoryName(full)!, Path.GetFullPath(solutionPath)));
        }
        return result;
    }

    private static HmiProjectRef ForProject(string hmiprojPath)
    {
        var full = Path.GetFullPath(hmiprojPath);
        return new HmiProjectRef(Path.GetFileNameWithoutExtension(full), full, Path.GetDirectoryName(full)!, FindSolution(full));
    }

    /// <summary>
    /// The nearest solution in the project folder or up to three levels above it that lists this project. A project
    /// can be in several solutions (a project may have one for the PLC and one for the HMI); the nearest, then the first by name,
    /// wins.
    /// </summary>
    public static string? FindSolution(string hmiprojPath)
    {
        var full = Path.GetFullPath(hmiprojPath);
        var directory = Path.GetDirectoryName(full);
        for (var level = 0; directory is not null && level <= SolutionSearchLevels; level++, directory = Path.GetDirectoryName(directory))
        {
            string[] solutions;
            try { solutions = Directory.GetFiles(directory, "*.sln"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var solution in solutions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                var solutionDirectory = Path.GetDirectoryName(solution)!;
                if (HmiProjectsIn(solution).Any(p => string.Equals(Path.GetFullPath(Path.Combine(solutionDirectory, p.Path)), full, StringComparison.OrdinalIgnoreCase)))
                    return solution;
            }
        }
        return null;
    }

    private static IEnumerable<(string Name, string Path)> HmiProjectsIn(string solutionPath)
    {
        string text;
        try { text = File.ReadAllText(solutionPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (Match m in SolutionProject.Matches(text))
        {
            var relative = m.Groups["path"].Value;
            if (string.Equals(m.Groups["type"].Value, HmiProjectTypeGuid, StringComparison.OrdinalIgnoreCase)
                || relative.EndsWith(".hmiproj", StringComparison.OrdinalIgnoreCase))
                yield return (m.Groups["name"].Value, relative);
        }
    }

    // Hidden and system folders ($Recycle.Bin, System Volume Information, .git, ...) never hold projects, and junctions
    // (e.g. a Packages junction into another checkout) would loop or double-count them. The attribute filter is applied
    // by the enumeration itself, so it costs no extra call per folder.
    private static readonly EnumerationOptions ChildDirectories = new()
    {
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private static readonly EnumerationOptions ProjectFiles = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

    private static void SearchDirectory(string root, TimeSpan budget, SearchState state)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            if (state.Visited >= MaxDirectories)
            {
                state.CapReason = $"stopped after {MaxDirectories} folders";
                return;
            }
            if (watch.Elapsed >= budget)
            {
                state.CapReason = $"stopped after {budget.TotalSeconds:0.#} s ({state.Visited} folders)";
                return;
            }
            var (directory, depth) = queue.Dequeue();
            state.Visited++;
            try
            {
                state.Found.AddRange(Directory.EnumerateFiles(directory, "*.hmiproj", ProjectFiles));
                if (depth >= MaxDepth)
                {
                    // One folder below the limit is enough to know; later ones are not enumerated again.
                    if (!state.DepthLimited)
                        state.DepthLimited = Directory.EnumerateDirectories(directory, "*", ChildDirectories)
                            .Any(child => Path.GetFileName(child) is var name && !HmiPaths.IsIgnoredDirectory(name) && !IsSkippedDirectory(name));
                    continue;
                }
                foreach (var child in Directory.EnumerateDirectories(directory, "*", ChildDirectories))
                {
                    var name = Path.GetFileName(child);
                    if (!HmiPaths.IsIgnoredDirectory(name) && !IsSkippedDirectory(name))
                        queue.Enqueue((child, depth + 1));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class SearchState
    {
        public List<string> Found { get; } = [];
        public int Visited { get; set; }
        public string? CapReason { get; set; }
        public bool DepthLimited { get; set; }
    }

    /// <summary>
    /// Dot folders (.git, .vs, .claude worktrees with copies of the same projects), TwinCAT PLC build output and the
    /// Windows, program and profile-data trees a search from C:\ would otherwise spend its whole budget in.
    /// </summary>
    private static bool IsSkippedDirectory(string name)
        => name.StartsWith('.') || SkippedDirectories.Contains(name);

    private static readonly IReadOnlySet<string> SkippedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "WinSxS", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "$WinREAgent",
        "System Volume Information", "Recovery", "PerfLogs", "AppData",
        "_Boot", "_CompileInfo", "_Libraries", "_Deployment",
    };

    /// <summary>
    /// File, folder or missing, with a time limit for network paths: Windows waits for the SMB timeout (10-20 s) on an
    /// unreachable host, and a typo in a UNC path then stalled every tool call. A local path is checked directly.
    /// </summary>
    private static (bool IsFile, bool IsDirectory) Probe(string full, string original)
    {
        if (!IsNetworkPath(full))
            return (File.Exists(full), Directory.Exists(full));
        var probe = Task.Run(() => (File.Exists(full), Directory.Exists(full)));
        if (!probe.Wait(NetworkProbeTimeout))
            throw new HmiPathUnreachableException(original, NetworkProbeTimeout);
        return probe.Result;
    }

    /// <summary>A UNC path (\\server\share\...) or a path on a mapped network drive.</summary>
    public static bool IsNetworkPath(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return true;
        if (!OperatingSystem.IsWindows() || Path.GetPathRoot(full) is not { Length: > 0 } root)
            return false;
        try { return new DriveInfo(root).DriveType == DriveType.Network; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// True when a project= value is meant as a path rather than a project name: it is rooted or holds a directory
    /// separator, is "." or "..", or names a .sln or .hmiproj. A path that does not exist should then be reported as missing instead
    /// of falling back to a name search over the whole project root (which took 10+ s and hid the typo).
    /// </summary>
    public static bool LooksLikePath(string value)
        => Path.IsPathRooted(value)
           || value.Trim() is "." or ".."
           || value.IndexOfAny(['\\', '/']) >= 0
           || value.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
           || value.EndsWith(".hmiproj", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A network path that did not answer within the probe timeout. An <see cref="IOException"/>, so callers that treat
/// I/O failures as "nothing found" keep working; the message names the path and the wait.
/// </summary>
public sealed class HmiPathUnreachableException(string path, TimeSpan timeout)
    : IOException($"'{path}' did not answer within {timeout.TotalSeconds:0} s (unreachable host or share?).")
{
    public string Path { get; } = path;
}
