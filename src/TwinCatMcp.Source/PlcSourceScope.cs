using System.Text.RegularExpressions;

namespace TwinCatMcp.Source;

/// <summary>
/// Finds the folders holding the PLC projects a solution actually contains, so the file-based source index
/// doesn't pick up unrelated copies that happen to sit in the same repository (old versions, other PLCs,
/// simulation projects): those made names ambiguous ("FB_Blink matches 2 objects").
///
/// Chain: .sln lists TwinCAT projects (.tsproj) and standalone PLC projects (.plcproj); a .tsproj names its
/// PLC projects through PrjFilePath, either inline or in its _Config\PLC\*.xti files, relative to the file
/// that holds it. The result is the folder of each PLC project; without any, the .tsproj folders; and
/// without those, the solution's own folder (the previous behaviour).
/// </summary>
public static partial class PlcSourceScope
{
    [GeneratedRegex(@"^Project\(""\{[^}]+\}""\)\s*=\s*""[^""]*""\s*,\s*""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex SolutionProject();

    [GeneratedRegex(@"PrjFilePath=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PrjFilePath();

    /// <param name="solutionOrProjectPath">A .sln, .tsproj or .plcproj file.</param>
    public static IReadOnlyList<string> Directories(string solutionOrProjectPath)
    {
        var path = Path.GetFullPath(solutionOrProjectPath);
        var baseDirectory = Path.GetDirectoryName(path)!;
        var extension = Path.GetExtension(path);

        var projectFiles = extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            ? ReadSolution(path)
            : [path];

        var plcProjects = new List<string>();
        var twinCatProjects = new List<string>();
        foreach (var file in projectFiles)
        {
            if (file.EndsWith(".plcproj", StringComparison.OrdinalIgnoreCase))
                plcProjects.Add(file);
            else if (file.EndsWith(".tsproj", StringComparison.OrdinalIgnoreCase))
            {
                twinCatProjects.Add(file);
                plcProjects.AddRange(PlcProjectsOf(file));
            }
        }

        var directories = (plcProjects.Count > 0 ? plcProjects : twinCatProjects)
            .Select(f => Path.GetDirectoryName(f)!)
            .Where(Directory.Exists)
            .ToList();

        return directories.Count > 0 ? Collapse(directories) : [baseDirectory];
    }

    private static IEnumerable<string> ReadSolution(string solution)
    {
        var directory = Path.GetDirectoryName(solution)!;
        string text;
        try { text = File.ReadAllText(solution); }
        catch (IOException) { yield break; }

        foreach (Match m in SolutionProject().Matches(text))
            yield return Path.GetFullPath(Path.Combine(directory, m.Groups[1].Value));
    }

    private static IEnumerable<string> PlcProjectsOf(string tsproj)
    {
        var directory = Path.GetDirectoryName(tsproj)!;
        var sources = new List<string> { tsproj };
        var plcConfig = Path.Combine(directory, "_Config", "PLC");
        if (Directory.Exists(plcConfig))
            sources.AddRange(Directory.EnumerateFiles(plcConfig, "*.xti"));

        foreach (var source in sources)
        {
            string text;
            try { text = File.ReadAllText(source); }
            catch (IOException) { continue; }

            foreach (Match m in PrjFilePath().Matches(text))
            {
                var plcproj = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, m.Groups[1].Value));
                if (File.Exists(plcproj))
                    yield return plcproj;
            }
        }
    }

    /// <summary>Drops duplicates and folders inside another listed folder.</summary>
    private static IReadOnlyList<string> Collapse(IEnumerable<string> directories)
    {
        var sorted = directories
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d.Length)
            .ToList();

        var result = new List<string>();
        foreach (var directory in sorted)
        {
            if (!result.Any(parent => directory.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                result.Add(directory);
        }
        return result;
    }
}
