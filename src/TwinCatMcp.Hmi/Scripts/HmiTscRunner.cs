using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>One TypeScript compiler message.</summary>
/// <param name="File">Project URL of the file, or the path as tsc printed it when it is outside the project; null for a global message.</param>
public sealed record HmiTscDiagnostic(string? File, int? Line, int? Column, string Severity, string Code, string Message);

/// <summary>The outcome of one tsc run.</summary>
/// <param name="Emitted">Files tsc wrote (--listEmittedFiles), as project URLs.</param>
public sealed record HmiTscResult(
    int ExitCode,
    bool TimedOut,
    IReadOnlyList<HmiTscDiagnostic> Diagnostics,
    IReadOnlyList<string> Emitted,
    string Node,
    string Tsc,
    TimeSpan Elapsed,
    string? OutputTail);

/// <summary>Where node and tsc were found, or why not.</summary>
public sealed record HmiTscTools(string? Node, string? Tsc, string? Problem);

/// <summary>
/// Runs the project's own TypeScript compiler the way the TypeScript MSBuild targets do at build time:
/// <c>node Packages\Microsoft.TypeScript.MSBuild.&lt;v&gt;\tools\tsc\tsc.js -p &lt;HMI&gt; --listEmittedFiles</c>, which writes
/// the .js (and .d.ts, .js.map) next to each .ts. Node is found as the MSBuild targets find it: Visual Studio's
/// MSBuild\Microsoft\VisualStudio\NodeJs, then PATH (TcXaeShell ships none). A subset of files is compiled through a
/// temporary tsconfig outside the project that extends the project's own, so the project's compiler options apply.
/// </summary>
public static partial class HmiTscRunner
{
    public const string TypeScriptPackageId = "Microsoft.TypeScript.MSBuild";

    /// <summary>Finds tsc.js (the version packages.config pins, else the newest restored one) and node.</summary>
    public static HmiTscTools Locate(HmiPackageSet packages, string? configuredNode = null)
    {
        var tsc = FindTsc(packages);
        var node = FindNode(configuredNode);
        string? problem = null;
        if (tsc is null)
            problem = $"No TypeScript compiler: {TypeScriptPackageId} is not restored in the solution's Packages folder" +
                      (packages.Find(TypeScriptPackageId) is { } pinned ? $" (packages.config pins {pinned.Version}); restore NuGet packages in XAE." : " and packages.config does not pin it.");
        else if (node is null)
            problem = "node.exe was not found (Visual Studio's MSBuild\\Microsoft\\VisualStudio\\NodeJs or PATH); install Node.js or the Visual Studio Node.js workload.";
        return new HmiTscTools(node, tsc, problem);
    }

    public static string? FindTsc(HmiPackageSet packages)
    {
        if (packages.Find(TypeScriptPackageId) is { Directory: { } pinned } && TscIn(pinned) is { } exact)
            return exact;
        if (packages.PackagesFolder is not { } folder || !Directory.Exists(folder))
            return null;
        return Directory.EnumerateDirectories(folder, TypeScriptPackageId + ".*")
            .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d)[(TypeScriptPackageId.Length + 1)..], out var v) ? v : null))
            .Where(x => x.Version is not null)
            .OrderByDescending(x => x.Version)
            .Select(x => TscIn(x.Dir))
            .FirstOrDefault(t => t is not null);
    }

    private static string? TscIn(string packageDirectory)
        => Path.Combine(packageDirectory, "tools", "tsc", "tsc.js") is var path && File.Exists(path) ? path : null;

    public static string? FindNode(string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            var vs = Path.Combine(root, "Microsoft Visual Studio");
            if (string.IsNullOrEmpty(root) || !Directory.Exists(vs))
                continue;
            try
            {
                // <version>\<edition>\MSBuild\Microsoft\VisualStudio\NodeJs\node.exe, newest version first.
                var found = Directory.EnumerateDirectories(vs)
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .SelectMany(v => Directory.EnumerateDirectories(v))
                    .Select(e => Path.Combine(e, "MSBuild", "Microsoft", "VisualStudio", "NodeJs", "node.exe"))
                    .FirstOrDefault(File.Exists);
                if (found is not null)
                    return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), OperatingSystem.IsWindows() ? "node.exe" : "node");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>
    /// The text of a temporary tsconfig that compiles only <paramref name="files"/> (full paths) with the project's
    /// options: it extends the project's tsconfig.json and repeats its "include" entries (the framework typings) as
    /// full paths, because "files"/"include" of an extending config replace the base's.
    /// </summary>
    public static string SubsetConfig(string projectTsconfig, IReadOnlyList<string> files)
    {
        var baseDirectory = Path.GetDirectoryName(projectTsconfig)!;
        var include = new JsonArray();
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(projectTsconfig), documentOptions: HmiJsonSchema.Options);
            if (root?["include"] is JsonArray entries)
                foreach (var entry in entries.OfType<JsonValue>().Select(e => e.TryGetValue<string>(out var s) ? s : null).OfType<string>())
                    include.Add(Slash(Path.GetFullPath(Path.Combine(baseDirectory, entry))));
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException) { }
        var config = new JsonObject
        {
            ["extends"] = Slash(projectTsconfig),
            ["files"] = new JsonArray(files.Select(f => (JsonNode)Slash(f)).ToArray()),
            ["include"] = include,
        };
        return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Runs tsc with <paramref name="configPath"/> (the project folder or a tsconfig file) and parses its output.</summary>
    public static async Task<HmiTscResult> RunAsync(string node, string tsc, string projectDirectory, string configPath, bool noEmit, TimeSpan timeout, CancellationToken ct)
    {
        var start = new ProcessStartInfo(node)
        {
            WorkingDirectory = projectDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(tsc);
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(configPath);
        start.ArgumentList.Add("--pretty");
        start.ArgumentList.Add("false");
        if (noEmit)
            start.ArgumentList.Add("--noEmit");
        else
            start.ArgumentList.Add("--listEmittedFiles");

        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {node}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var timedOut = false;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(timeout);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                // Only this compiler process (never by name): it was started here.
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (ct.IsCancellationRequested)
                    throw;
                timedOut = true;
            }
        }
        var output = (await SafeAsync(stdout)) + (await SafeAsync(stderr));
        var (diagnostics, emitted) = Parse(output, projectDirectory);
        var tail = output.Length > 1500 ? output[^1500..] : output;
        return new HmiTscResult(timedOut ? -1 : process.ExitCode, timedOut, diagnostics, emitted, node, tsc, watch.Elapsed,
            diagnostics.Count == 0 && process.ExitCode != 0 ? tail.Trim() : null);
    }

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task; }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { return ""; }
    }

    /// <summary>
    /// Parses tsc's --pretty false output: "Pages/X.ts(4,17): error TS2304: Cannot find name 'y'.", global
    /// "error TS5083: …" lines, and "TSFILE: C:/…/X.js" lines from --listEmittedFiles. Continuation lines (indented
    /// message chains) are appended to the message before them.
    /// </summary>
    public static (IReadOnlyList<HmiTscDiagnostic> Diagnostics, IReadOnlyList<string> Emitted) Parse(string output, string projectDirectory)
    {
        var diagnostics = new List<HmiTscDiagnostic>();
        var emitted = new List<string>();
        foreach (var raw in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
                continue;
            if (line.StartsWith("TSFILE: ", StringComparison.Ordinal))
            {
                emitted.Add(ToProjectPath(line["TSFILE: ".Length..].Trim(), projectDirectory));
                continue;
            }
            if (FileDiagnostic().Match(line) is { Success: true } m)
            {
                diagnostics.Add(new HmiTscDiagnostic(ToProjectPath(m.Groups["file"].Value, projectDirectory), int.Parse(m.Groups["line"].Value), int.Parse(m.Groups["col"].Value),
                    m.Groups["sev"].Value, m.Groups["code"].Value, m.Groups["msg"].Value));
                continue;
            }
            if (GlobalDiagnostic().Match(line) is { Success: true } g)
            {
                diagnostics.Add(new HmiTscDiagnostic(null, null, null, g.Groups["sev"].Value, g.Groups["code"].Value, g.Groups["msg"].Value));
                continue;
            }
            if (char.IsWhiteSpace(raw.FirstOrDefault()) && diagnostics.Count > 0)
            {
                var last = diagnostics[^1];
                diagnostics[^1] = last with { Message = last.Message + " " + line.Trim() };
            }
        }
        return (diagnostics, emitted);
    }

    /// <summary>A project URL for a path inside the project, else the path as given.</summary>
    internal static string ToProjectPath(string path, string projectDirectory)
    {
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectDirectory, path));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return HmiPaths.ToUrl(full[root.Length..]);
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static string Slash(string path) => path.Replace('\\', '/');

    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): (?<sev>error|warning|message) (?<code>TS\d+): (?<msg>.*)$")]
    private static partial Regex FileDiagnostic();

    [GeneratedRegex(@"^(?<sev>error|warning|message) (?<code>TS\d+): (?<msg>.*)$")]
    private static partial Regex GlobalDiagnostic();
}
