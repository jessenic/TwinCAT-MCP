using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Project;

public sealed partial class HmiProject
{
    private const int MaxScannedFiles = 50000;

    // A clone or copy writes Foo.js and then Foo.ts a millisecond apart (git checks out in name order), which would
    // make every fresh clone look uncompiled (seen on two real projects). Saving a .ts in the IDE
    // after its last compile is seconds apart at the least.
    private static readonly TimeSpan CompileTolerance = TimeSpan.FromSeconds(2);

    private static readonly string[] SourceExtensions = [".view", ".content", ".usercontrol", ".function.json", ".ts", ".js"];

    // Module syntax at the top level of a file: import statements and re-exports. A namespace-style script has
    // "export function" inside "module TcHmi.Functions.X { ... }", which is legal with module:none, so a plain
    // export is not flagged; "export default" only exists in modules.
    private static readonly Regex ModuleSyntax = new(
        @"^\s*(import\s+(?:type\s+)?(?:[\w*{}\s,]+\s+from\s+)?['""]|import\s*\{|export\s+(?:type\s+)?(?:\*|\{[^}]*\})\s*(?:as\s+\w+\s+)?from\s+['""]|export\s+default\b)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>
    /// Compares the three places a page or script has to be known (disk, .hmiproj, tchmiconfig.json) and the
    /// TypeScript output against its sources. The issues are the ones that make the runtime fail quietly: a user
    /// control that is not registered, a function the framework never loads, a .js older than its .ts, or ESM
    /// syntax in a module:none project that compiles but fails at load. Load problems come first.
    /// </summary>
    public IReadOnlyList<HmiProjectIssue> CheckConsistency()
    {
        var issues = new List<HmiProjectIssue>(LoadIssues);
        var disk = ScanSourceFiles();
        var inProject = new HashSet<string>(Items.Select(i => i.Url), StringComparer.OrdinalIgnoreCase);
        bool OnDisk(string url) => disk.ContainsKey(url);

        // A missing page or script breaks navigation or a function at runtime; a missing helper file (one real project lists an
        // invisible .eslintrc.json and packages.xsd that were never committed) only clutters the project.
        foreach (var item in Items.Where(i => !i.Exists && !i.Include.Contains("$(", StringComparison.Ordinal)))
        {
            var source = item.Kind is HmiItemKind.View or HmiItemKind.Content or HmiItemKind.UserControl or HmiItemKind.UserControlConfig
                or HmiItemKind.Function or HmiItemKind.FunctionDescription or HmiItemKind.Script;
            issues.Add(new HmiProjectIssue("MISSING_FILE", source ? HmiIssueSeverity.Error : HmiIssueSeverity.Warning, item.Url,
                $"'{item.Url}' is in {Name}.hmiproj but not on disk."));
        }

        // tchmiconfig entries are compared in URL form: 1.12 projects also write backslashes (Localization\de-DE.localization).
        static HashSet<string> Urls(IEnumerable<string>? entries)
            => new((entries ?? []).Select(e => ProjectFileUrl(e, "") ?? e), StringComparer.OrdinalIgnoreCase);
        var registeredScripts = Urls(Config?.UserFunctions.Concat(Config.DependencyFiles.Select(d => d.Name)));
        var registeredFunctionStems = new HashSet<string>(Urls(Config?.UserFunctions).Select(StemOf), StringComparer.OrdinalIgnoreCase);
        var registeredUserControls = Urls(Config?.UserControls);
        var registeredContent = Urls(Config?.Content);

        foreach (var (url, full) in disk.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            var lower = url.ToLowerInvariant();
            var isTs = lower.EndsWith(".ts");
            var isJs = lower.EndsWith(".js");
            var hasTs = isJs && OnDisk(StemOf(url) + ".ts");

            if (isJs && !hasTs && !inProject.Contains(url))
            {
                if (registeredScripts.Contains(url))
                    issues.Add(new HmiProjectIssue("UNREGISTERED_FILE", HmiIssueSeverity.Warning, url,
                        $"'{url}' is registered in tchmiconfig.json but not in {Name}.hmiproj, so the IDE drops the registration on its next re-sync."));
                else
                    issues.Add(new HmiProjectIssue("ORPHAN_SCRIPT", HmiIssueSeverity.Warning, url,
                        $"'{url}' has no .ts source, is not in {Name}.hmiproj and is not registered in tchmiconfig.json; the runtime never loads it."));
            }
            else if (!isJs && !lower.EndsWith(".function.json") && !inProject.Contains(url))
            {
                issues.Add(new HmiProjectIssue("UNREGISTERED_FILE", HmiIssueSeverity.Warning, url,
                    $"'{url}' is on disk but not in {Name}.hmiproj; the IDE does not show or build it."));
            }

            if (isTs)
                CheckCompiled(url, full, disk, issues);

            if (Config is null)
                continue;
            if (lower.EndsWith(".usercontrol") && !registeredUserControls.Contains(url))
                issues.Add(new HmiProjectIssue("UNREGISTERED_USERCONTROL", HmiIssueSeverity.Error, url,
                    $"'{url}' is not in tchmiconfig.json userControls; pages that use it fail with \"Required TargetUserControl ... is missing\"."));
            if (lower.EndsWith(".function.json") && !registeredFunctionStems.Contains(StemOf(url)))
                issues.Add(new HmiProjectIssue("UNREGISTERED_FUNCTION", HmiIssueSeverity.Error, url,
                    $"'{url}' has no tchmiconfig.json userFunctions entry ('{StemOf(url)}.js'); the framework never registers the function."));
            if (lower.EndsWith(".content") && !registeredContent.Contains(url))
                issues.Add(new HmiProjectIssue("CONTENT_NOT_REGISTERED", HmiIssueSeverity.Info, url,
                    $"'{url}' is not in tchmiconfig.json content; it still loads in a region, but without the content settings (preload, keepAlive)."));
        }

        if (Config is not null)
            CheckStaleEntries(Config, disk, issues);

        if (Tsconfig?.Module is null || Tsconfig.Module.Equals("none", StringComparison.OrdinalIgnoreCase))
            CheckModuleSyntax(disk, issues);

        return issues
            .OrderBy(i => i.Severity)
            .ThenBy(i => i.Code, StringComparer.Ordinal)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void CheckCompiled(string url, string full, Dictionary<string, string> disk, List<HmiProjectIssue> issues)
    {
        var jsUrl = StemOf(url) + ".js";
        if (!disk.TryGetValue(jsUrl, out var js))
            issues.Add(new HmiProjectIssue("TS_NOT_COMPILED", HmiIssueSeverity.Warning, url,
                $"'{url}' has no compiled '{jsUrl}'; the server serves the .js, so the script does not run until it is compiled."));
        else if (File.GetLastWriteTimeUtc(full) - File.GetLastWriteTimeUtc(js) > CompileTolerance)
            issues.Add(new HmiProjectIssue("TS_NOT_COMPILED", HmiIssueSeverity.Warning, url,
                $"'{url}' is newer than '{jsUrl}'; the browser runs the old .js until the TypeScript is compiled."));
    }

    private void CheckStaleEntries(HmiConfig config, Dictionary<string, string> disk, List<HmiProjectIssue> issues)
    {
        foreach (var (raw, where) in config.ReferencedFiles().DistinctBy(r => (r.Url.ToLowerInvariant(), r.Where)))
        {
            if (ProjectFileUrl(raw, where) is not { } url)
                continue;
            string full;
            try { full = FullPathOf(url); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException) { continue; }
            if (File.Exists(full))
                continue;
            // A registered .js that only lacks compilation is reported once, as TS_NOT_COMPILED on its .ts.
            if (url.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && disk.ContainsKey(StemOf(url) + ".ts"))
                continue;
            issues.Add(new HmiProjectIssue("STALE_REGISTRY_ENTRY", HmiIssueSeverity.Warning, url,
                $"tchmiconfig.json {where} lists '{raw}', which does not exist (left behind by a delete or rename)."));
        }
    }

    /// <summary>
    /// The project-relative URL a tchmiconfig entry points at, or null when it is not a project file: absolute URLs,
    /// MSBuild macros, package resources ("/Beckhoff.TwinCAT.HMI.Controls/..." - the first segment is a package id)
    /// and the framework's built-in login page (loginPage "Default", seen on a real project). A root-relative project path
    /// ("/Pages/LoginPage.html", seen on a real project) is a project file and is checked.
    /// </summary>
    internal static string? ProjectFileUrl(string entry, string where)
    {
        if (entry.Contains(':') || entry.Contains("$(", StringComparison.Ordinal))
            return null;
        var url = entry.Replace('\\', '/'); // not HmiPaths.ToUrl: the leading '/' tells package resources apart
        if (where == "loginPage" && !url.Contains('/') && !url.Contains('.'))
            return null;
        if (!url.StartsWith('/'))
            return url;
        var trimmed = url.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        if (trimmed.Length == 0 || (slash > 0 && trimmed[..slash].Contains('.')))
            return null;
        return trimmed;
    }

    private static void CheckModuleSyntax(Dictionary<string, string> disk, List<HmiProjectIssue> issues)
    {
        foreach (var (url, full) in disk.Where(d => d.Key.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)))
        {
            string text;
            try { text = File.ReadAllText(full); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var match = ModuleSyntax.Match(StripComments(text));
            if (match.Success)
                issues.Add(new HmiProjectIssue("ESM_IN_MODULE_NONE", HmiIssueSeverity.Error, url,
                    $"'{url}' uses module syntax ('{match.Value.Trim()}') but tsconfig module is none (or unset); it compiles but fails at load. Use a namespace-style script with registerFunctionEx."));
        }
    }

    // Line and block comments, so a commented-out import does not count. Strings are left alone: a false
    // positive needs an import statement at the start of a line inside a template string, which is rare enough.
    private static string StripComments(string text)
        => Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", m => new string('\n', m.Value.Count(c => c == '\n')), RegexOptions.Singleline);

    /// <summary>
    /// Pages, user controls, function descriptions and scripts on disk, by project URL. Build output, packages,
    /// server working folders and the IDE's backup_* folders are skipped; .d.ts and .js.map are not sources.
    /// </summary>
    private Dictionary<string, string> ScanSourceFiles()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(Directory);
        while (stack.Count > 0 && result.Count < MaxScannedFiles)
        {
            var directory = stack.Pop();
            try
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)
                        || !SourceExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    result[HmiPaths.RelativeUrl(Directory, file)] = file;
                }
                foreach (var child in System.IO.Directory.EnumerateDirectories(directory))
                {
                    if (HmiPaths.IsIgnoredDirectory(Path.GetFileName(child)))
                        continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    stack.Push(child);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }
}
