using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Files;

/// <summary>An IDE process (TcXaeShell or Visual Studio) that has a solution containing the HMI project open.</summary>
/// <param name="Evidence">"command line" (the solution's path is on its command line) or "window title" (a top-level window of it is titled with the solution's name).</param>
public sealed record HmiXaeHolder(int ProcessId, string Name, string Evidence);

/// <summary>
/// Finds IDE processes that have an HMI project's solution open when no engineering server says so (the server
/// crashed, is restarting after a port clash, or the project is still loading). Read-only and without attaching to
/// anything or calling into the IDE: it reads the command lines of TcXaeShell/devenv processes (Win32_Process) and the
/// captions of their top-level windows (GetWindowText; Visual Studio titles its main window "&lt;solution&gt; - &lt;IDE&gt;",
/// hidden or not). XAE keeps no file of the solution folder open while a solution is loaded (checked with the Restart
/// Manager over all 5715 files of a loaded project), so open handles are no signal. A title only names the solution,
/// so a different solution with the same file name also counts: Files mode then refuses rather than risk it.
/// </summary>
public static class HmiXaeHolders
{
    /// <summary>Process names of the IDEs that can host a TwinCAT HMI project.</summary>
    public static bool IsIdeProcessName(string? name)
        => name is not null && (name.StartsWith("TcXaeShell", StringComparison.OrdinalIgnoreCase) || name.Equals("devenv.exe", StringComparison.OrdinalIgnoreCase)
                                || name.Equals("devenv", StringComparison.OrdinalIgnoreCase));

    /// <summary>"the IDE process 1234 (TcXaeShell.exe, window title)".</summary>
    public static string Describe(IReadOnlyList<HmiXaeHolder> holders)
        => (holders.Count == 1 ? "the IDE process " : "the IDE processes ") + string.Join(", ", holders.Select(h => $"{h.ProcessId} ({h.Name}, {h.Evidence})"));

    /// <summary>
    /// IDE processes that have <paramref name="solutionPath"/>, or a solution in the project folder or one of its
    /// four nearest parent folders, open. Empty when none is found (or not on Windows).
    /// </summary>
    public static IReadOnlyList<HmiXaeHolder> Find(string? solutionPath, string projectDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return [];
        var solutions = CandidateSolutions(solutionPath, projectDirectory);
        if (solutions.Count == 0)
            return [];
        var names = solutions.Select(Path.GetFileNameWithoutExtension).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new List<HmiXaeHolder>();
        var processes = IdeProcesses();
        var titles = processes.Count > 0 ? WindowTitles(processes.Select(p => p.ProcessId).ToHashSet()) : [];
        foreach (var process in processes)
        {
            if (SolutionTokens(process.CommandLine).Any(token => solutions.Any(s => SamePath(s, token))))
                result.Add(new HmiXaeHolder(process.ProcessId, process.Name, "command line"));
            else if (titles.TryGetValue(process.ProcessId, out var captions) && captions.Any(c => names.Any(n => TitleNamesSolution(c, n))))
                result.Add(new HmiXaeHolder(process.ProcessId, process.Name, "window title"));
        }
        return result.OrderBy(h => h.ProcessId).ToList();
    }

    /// <summary>True for a Visual Studio caption of the solution: "Demo - TcXaeShell", "Demo (Running) - Microsoft Visual Studio", "Demo".</summary>
    public static bool TitleNamesSolution(string caption, string solutionName)
        => Regex.IsMatch(caption, "^" + Regex.Escape(solutionName) + @"(\s+\(.*?\))?(\s+-\s+.*)?$", RegexOptions.IgnoreCase);

    /// <summary>The solution files that may contain the project: the given one, and *.sln/*.slnx in the project folder and up to four parents.</summary>
    internal static List<string> CandidateSolutions(string? solutionPath, string projectDirectory)
    {
        var result = new List<string>();
        if (!string.IsNullOrWhiteSpace(solutionPath))
            result.Add(Path.GetFullPath(solutionPath));
        var directory = Path.GetFullPath(projectDirectory);
        for (var level = 0; level < 5 && !string.IsNullOrEmpty(directory); level++)
        {
            try
            {
                result.AddRange(Directory.EnumerateFiles(directory, "*.sln").Concat(Directory.EnumerateFiles(directory, "*.slnx")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            directory = Path.GetDirectoryName(directory);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Paths ending in .sln or .slnx on a command line (quoted or not).</summary>
    internal static IEnumerable<string> SolutionTokens(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            yield break;
        foreach (Match match in Regex.Matches(commandLine, "\"(?<p>[^\"]+?\\.slnx?)\"|(?<p>[^\\s\"]+?\\.slnx?)(?=\\s|$)", RegexOptions.IgnoreCase))
            yield return match.Groups["p"].Value;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(HmiPathIdentity.Normalize(a), HmiPathIdentity.Normalize(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private sealed record IdeProcess(int ProcessId, string Name, string? CommandLine);

    [SupportedOSPlatform("windows")]
    private static List<IdeProcess> IdeProcesses()
    {
        var result = new List<IdeProcess>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE Name LIKE 'TcXaeShell%' OR Name = 'devenv.exe'");
            using var collection = searcher.Get();
            foreach (var item in collection.Cast<ManagementObject>())
            {
                using (item)
                    result.Add(new IdeProcess(Convert.ToInt32(item["ProcessId"], CultureInfo.InvariantCulture), item["Name"] as string ?? "", item["CommandLine"] as string));
            }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException) { }
        return result;
    }

    // ---- top-level window captions (GetWindowText of another process's window reads the stored caption; no message is sent) ----

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int maxCount);

    /// <summary>The non-empty captions of the top-level windows of the given processes, hidden ones included.</summary>
    internal static Dictionary<int, List<string>> WindowTitles(IReadOnlySet<int> processIds)
    {
        var result = new Dictionary<int, List<string>>();
        if (!OperatingSystem.IsWindows())
            return result;
        try
        {
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var pid);
                if (!processIds.Contains((int)pid))
                    return true;
                var length = GetWindowTextLengthW(window);
                if (length <= 0)
                    return true;
                var text = new StringBuilder(length + 1);
                if (GetWindowTextW(window, text, text.Capacity) > 0)
                {
                    if (!result.TryGetValue((int)pid, out var list))
                        result[(int)pid] = list = [];
                    list.Add(text.ToString());
                }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return result;
    }
}
