using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace TwinCatMcp.Hmi.Project;

/// <summary>What a project item is, from its file name (and, for scripts, whether it has a .function.json).</summary>
public enum HmiItemKind
{
    View,
    Content,
    UserControl,
    /// <summary>The .usercontrol.json that declares a user control's parameters.</summary>
    UserControlConfig,
    /// <summary>A .ts or .js with a sibling .function.json (a function or code-behind).</summary>
    Function,
    /// <summary>The .function.json that describes a function to the framework.</summary>
    FunctionDescription,
    /// <summary>A .ts or .js without a .function.json.</summary>
    Script,
    Theme,
    Stylesheet,
    Localization,
    Image,
    Font,
    Json,
    Other,
}

/// <summary>
/// A file item of the .hmiproj. <see cref="Include"/> is the .hmiproj spelling (backslashes), <see cref="Url"/> the
/// one tchmiconfig.json and the server use. <see cref="IncludeAs"/> is the JavaScript module metadata the item wizard
/// writes (e.g. JavascriptModule); null on most items.
/// </summary>
public sealed record HmiProjectItem(string Include, string Url, HmiItemKind Kind, string? DependentUpon, string? IncludeAs, bool Exists);

/// <summary>
/// A PLC type file the project imports symbols from. <see cref="FileName"/> is stored relative to the solution folder
/// (e.g. "ExampleHmi\PLC1\PLC1.tmc" next to the HMI folder, not inside it); <see cref="FullPath"/> is where it was
/// found, or the solution-relative guess when it is missing.
/// </summary>
public sealed record HmiTmcFile(string FileName, string? RootNamespace, bool IsFromSolution, string FullPath, bool Exists);

/// <summary>The .hmiproj properties an agent needs. Ports are the configured ones; the live server may use others.</summary>
public sealed record HmiProjectProperties(
    string? Title,
    string? DefaultLanguage,
    int? CommunicationServerPort,
    int? CommunicationServerAuthPort,
    string? HmiRecent,
    string? TcHmiCreatorVersion,
    IReadOnlyList<HmiTmcFile> TmcFiles);

/// <summary>A NuGet package from packages.config and whether it is restored into the solution's Packages folder.</summary>
public sealed record HmiPackageRef(string Id, string Version, bool Restored);

/// <summary>The TypeScript settings that decide which script style compiles: module "none" needs namespace scripts.</summary>
public sealed record HmiTsconfig(string SourceFile, string? Module, IReadOnlyList<string> Files);

/// <summary>
/// A TwinCAT HMI (TE2000) project read from disk: .hmiproj properties and items, Properties/tchmiconfig.json,
/// tsconfig and packages.config. Reading never changes a file and never opens Server/** (that is
/// <see cref="HmiServerConfigReader"/>'s job), so it is safe while the IDE has the project loaded.
///
/// Only the .hmiproj is required. Everything else is optional: a missing or broken file is reported in
/// <see cref="LoadIssues"/> and the matching property is null, because a half-restored clone or a project with a
/// hand-broken tchmiconfig is exactly when an agent needs to look at it.
/// </summary>
public sealed partial class HmiProject
{
    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static readonly string[] ItemElements = ["Content", "None", "TypeScriptCompile", "Compile", "EmbeddedResource"];

    private HmiProject(string hmiprojPath)
    {
        HmiprojPath = hmiprojPath;
        Directory = Path.GetDirectoryName(hmiprojPath)!;
        Name = Path.GetFileNameWithoutExtension(hmiprojPath);
        SolutionDirectory = HmiProjectLocator.FindSolution(hmiprojPath) is { } solution
            ? Path.GetDirectoryName(solution)
            : FindSolutionDirectory(Directory);
    }

    /// <summary>The project name the IDE uses (the .hmiproj file name, e.g. "HMI"), not the &lt;Name&gt; property.</summary>
    public string Name { get; }
    public string HmiprojPath { get; }
    public string Directory { get; }

    /// <summary>
    /// The folder of the solution that lists the project (or, when none does, the nearest folder at or above the
    /// project that holds a .sln); packages and TMC paths are relative to it. A PLC-only solution next to the HMI
    /// must not win over the solution that actually builds it, or packages resolve against the wrong Packages folder.
    /// </summary>
    public string? SolutionDirectory { get; }

    public HmiProjectProperties Properties { get; private set; } = null!;
    public IReadOnlyList<HmiProjectItem> Items { get; private set; } = [];

    /// <summary>Folder items, without the trailing backslash ("Pages\Settings").</summary>
    public IReadOnlyList<string> Folders { get; private set; } = [];

    /// <summary>Properties/tchmiconfig.json, or null when it is missing or not valid JSON (see <see cref="LoadIssues"/>).</summary>
    public HmiConfig? Config { get; private set; }

    /// <summary>tsconfig.json, or tsconfig.tpl.json when the generated file is missing; null when neither is readable.</summary>
    public HmiTsconfig? Tsconfig { get; private set; }

    public IReadOnlyList<HmiPackageRef> Packages { get; private set; } = [];

    /// <summary>"14.x", "1.12", "1.10" (legacy, treat as read-only) or null when nothing tells.</summary>
    public string? Generation { get; private set; }

    /// <summary>Optional files that were missing or unreadable when the project was loaded.</summary>
    public IReadOnlyList<HmiProjectIssue> LoadIssues { get; private set; } = [];

    /// <summary>Reads a project. Throws when the .hmiproj itself is missing or is not XML; never for other files.</summary>
    public static HmiProject Load(string hmiprojPath)
    {
        var full = Path.GetFullPath(hmiprojPath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"HMI project '{hmiprojPath}' does not exist.", full);

        XDocument document;
        try { document = XDocument.Load(full); }
        catch (XmlException e) { throw new InvalidDataException($"'{full}' is not a valid .hmiproj: {e.Message}", e); }

        var project = new HmiProject(full);
        var issues = new List<HmiProjectIssue>();
        project.ReadProjectFile(document, issues);
        project.Config = HmiConfig.TryLoad(Path.Combine(project.Directory, "Properties", "tchmiconfig.json"), issues);
        project.Tsconfig = ReadTsconfig(project.Directory, issues);
        project.Packages = project.ReadPackages(issues);
        project.Generation = DetectGeneration(
            project.Properties.HmiRecent,
            project.Packages.FirstOrDefault(p => p.Id.Equals("Beckhoff.TwinCAT.HMI.Framework", StringComparison.OrdinalIgnoreCase))?.Version,
            project.Properties.TcHmiCreatorVersion);
        project.LoadIssues = issues;
        return project;
    }

    /// <summary>Full path of a project-relative URL or include; '..' escapes resolve but are not rejected here.</summary>
    internal string FullPathOf(string relative)
        => Path.GetFullPath(Path.Combine(Directory, HmiPaths.ToInclude(relative)));

    private void ReadProjectFile(XDocument document, List<HmiProjectIssue> issues)
    {
        // MSBuild property groups: the unconditional ones carry the HMI settings; conditional groups are per
        // configuration and never hold them. As in MSBuild, a later definition overrides an earlier one.
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in document.Descendants().Where(e => e.Name.LocalName == "PropertyGroup" && e.Attribute("Condition") is null))
        foreach (var property in group.Elements())
            properties[property.Name.LocalName] = property.Value;

        string? Get(string name) => properties.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        int? GetInt(string name) => int.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

        Properties = new HmiProjectProperties(
            Get("HmiTitle"),
            Get("HmiDefaultLanguage"),
            GetInt("HmiCommunicationServerPort"),
            GetInt("HmiCommunicationServerAuthPort"),
            Get("HmiRecent"),
            Get("TcHmiCreatorVersion"),
            ReadTmcFiles(Get("HmiTmcFiles"), issues));

        var folders = new List<string>();
        var raw = new List<(string Include, string? DependentUpon, string? IncludeAs)>();
        foreach (var element in document.Descendants().Where(e => e.Parent?.Name.LocalName == "ItemGroup"))
        {
            var include = (string?)element.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include))
                continue;
            if (element.Name.LocalName == "Folder")
            {
                folders.Add(include.TrimEnd('\\', '/'));
                continue;
            }
            if (!ItemElements.Contains(element.Name.LocalName))
                continue;
            raw.Add((include, Metadata(element, "DependentUpon"), Metadata(element, "IncludeAs")));
        }

        // The IDE sometimes writes the same Include more than once (a 1.12-generation project lists each code-behind
        // script three times, one of them "DependentUpon" itself); merge them into one item.
        var functionDescriptions = new HashSet<string>(
            raw.Select(r => UrlOfInclude(r.Include)).Where(u => u.EndsWith(".function.json", StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);
        var items = new List<HmiProjectItem>();
        foreach (var group in raw.GroupBy(r => UrlOfInclude(r.Include), StringComparer.OrdinalIgnoreCase))
        {
            var include = group.First().Include;
            var url = group.Key;
            var dependentUpon = group.Select(r => r.DependentUpon).FirstOrDefault(d => d is not null && !string.Equals(UrlOfInclude(d), url, StringComparison.OrdinalIgnoreCase));
            var includeAs = group.Select(r => r.IncludeAs).FirstOrDefault(i => i is not null);
            var full = FullPathOf(url);
            items.Add(new HmiProjectItem(include, url, KindOf(url, functionDescriptions.Contains(FunctionDescriptionUrl(url)) || File.Exists(FullPathOf(FunctionDescriptionUrl(url)))),
                dependentUpon, includeAs, File.Exists(full)));
        }
        Items = items;
        Folders = folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The URL of an Include. MSBuild escapes special characters in item specs as %XX, so the IDE writes
    /// "fan %281%29.svg" for the file "fan (1).svg" (seen on a real project); the URL and the file on disk use the
    /// real name. Include itself stays as written, because that is what has to be matched when the .hmiproj is edited.
    /// </summary>
    internal static string UrlOfInclude(string include)
        => HmiPaths.ToUrl(include.Contains('%') ? MsBuildEscape.Replace(include, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()) : include);

    private static readonly System.Text.RegularExpressions.Regex MsBuildEscape = new("%([0-9A-Fa-f]{2})", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? Metadata(XElement element, string name)
    {
        var value = (string?)element.Attribute(name) ?? element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>"Functions/Format.ts" -> "Functions/Format.function.json".</summary>
    internal static string FunctionDescriptionUrl(string scriptUrl)
        => StemOf(scriptUrl) + ".function.json";

    /// <summary>The URL without its script or description extension: "A/B.function.json", "A/B.ts", "A/B.js" -> "A/B".</summary>
    internal static string StemOf(string url)
    {
        foreach (var extension in new[] { ".function.json", ".d.ts", ".ts", ".js" })
            if (url.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return url[..^extension.Length];
        return url;
    }

    internal static HmiItemKind KindOf(string url, bool hasFunctionDescription)
    {
        var name = url.ToLowerInvariant();
        if (name.EndsWith(".usercontrol.json")) return HmiItemKind.UserControlConfig;
        if (name.EndsWith(".function.json")) return HmiItemKind.FunctionDescription;
        if (name.EndsWith(".d.ts")) return HmiItemKind.Other;
        return Path.GetExtension(name) switch
        {
            ".view" => HmiItemKind.View,
            ".content" => HmiItemKind.Content,
            ".usercontrol" => HmiItemKind.UserControl,
            ".ts" or ".js" => hasFunctionDescription ? HmiItemKind.Function : HmiItemKind.Script,
            ".theme" => HmiItemKind.Theme,
            ".css" => HmiItemKind.Stylesheet,
            ".localization" => HmiItemKind.Localization,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".ico" or ".bmp" or ".webp" => HmiItemKind.Image,
            ".woff" or ".woff2" or ".ttf" or ".otf" or ".eot" => HmiItemKind.Font,
            ".json" => HmiItemKind.Json,
            _ => HmiItemKind.Other,
        };
    }

    /// <summary>
    /// HmiTmcFiles is a JSON array inside an MSBuild property. FileName is relative to the solution folder in the
    /// projects seen so far; the project folder is tried as well so a project kept next to its PLC still resolves.
    /// </summary>
    private IReadOnlyList<HmiTmcFile> ReadTmcFiles(string? json, List<HmiProjectIssue> issues)
    {
        if (json is null)
            return [];
        var result = new List<HmiTmcFile>();
        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("FileName", out var fileName) || fileName.ValueKind != JsonValueKind.String)
                    continue;
                var name = fileName.GetString()!;
                var rootNamespace = entry.TryGetProperty("RootNamespace", out var ns) && ns.ValueKind == JsonValueKind.String ? ns.GetString() : null;
                var fromSolution = entry.TryGetProperty("IsFromSolution", out var fs) && fs.ValueKind == JsonValueKind.True;
                var (full, exists) = ResolveTmc(name);
                result.Add(new HmiTmcFile(name, rootNamespace, fromSolution, full, exists));
            }
        }
        catch (JsonException e)
        {
            issues.Add(new HmiProjectIssue("INVALID_TMC_LIST", HmiIssueSeverity.Warning, HmiPaths.ToUrl(Path.GetFileName(HmiprojPath)),
                $"HmiTmcFiles in the .hmiproj is not valid JSON (line {e.LineNumber + 1}); PLC type files are not listed."));
        }
        return result;
    }

    private (string FullPath, bool Exists) ResolveTmc(string fileName)
    {
        var relative = fileName.Replace('/', '\\');
        if (Path.IsPathRooted(relative))
            return (Path.GetFullPath(relative), File.Exists(relative));
        var candidates = new List<string>();
        if (SolutionDirectory is not null)
            candidates.Add(SolutionDirectory);
        candidates.Add(Directory);
        if (Path.GetDirectoryName(Directory) is { } parent)
            candidates.Add(parent);
        foreach (var baseDirectory in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(Path.Combine(baseDirectory, relative));
            if (File.Exists(full))
                return (full, true);
        }
        return (Path.GetFullPath(Path.Combine(candidates[0], relative)), false);
    }

    private static string? FindSolutionDirectory(string projectDirectory)
    {
        var directory = projectDirectory;
        for (var level = 0; directory is not null && level <= 3; level++, directory = Path.GetDirectoryName(directory))
        {
            try
            {
                if (System.IO.Directory.EnumerateFiles(directory, "*.sln").Any())
                    return directory;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static HmiTsconfig? ReadTsconfig(string projectDirectory, List<HmiProjectIssue> issues)
    {
        foreach (var name in new[] { "tsconfig.json", "tsconfig.tpl.json" })
        {
            var path = Path.Combine(projectDirectory, name);
            if (!File.Exists(path))
                continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
                var root = document.RootElement;
                string? module = null;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("compilerOptions", out var options)
                    && options.ValueKind == JsonValueKind.Object && options.TryGetProperty("module", out var m) && m.ValueKind == JsonValueKind.String)
                    module = m.GetString();
                var files = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("files", out var f) && f.ValueKind == JsonValueKind.Array
                    ? f.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : [];
                return new HmiTsconfig(name, module, files);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                issues.Add(new HmiProjectIssue("INVALID_TSCONFIG", HmiIssueSeverity.Warning, name, $"{name} could not be read: {Describe(e)}"));
            }
        }
        return null;
    }

    private IReadOnlyList<HmiPackageRef> ReadPackages(List<HmiProjectIssue> issues)
    {
        var path = Path.Combine(Directory, "packages.config");
        if (!File.Exists(path))
            return [];
        try
        {
            var document = XDocument.Load(path);
            var packagesFolder = Path.Combine(SolutionDirectory ?? Path.GetDirectoryName(Directory) ?? Directory, "Packages");
            return document.Descendants("package")
                .Select(p => ((string?)p.Attribute("id"), (string?)p.Attribute("version")))
                .Where(p => p.Item1 is not null && p.Item2 is not null)
                .Select(p => new HmiPackageRef(p.Item1!, p.Item2!, System.IO.Directory.Exists(Path.Combine(packagesFolder, $"{p.Item1}.{p.Item2}"))))
                .ToList();
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException)
        {
            issues.Add(new HmiProjectIssue("INVALID_PACKAGES_CONFIG", HmiIssueSeverity.Warning, "packages.config", $"packages.config could not be read: {Describe(e)}"));
            return [];
        }
    }

    /// <summary>
    /// The project generation. HmiRecent is the engineering version that last saved the project (14.19.60.1, or
    /// 1.12.760.37 for the older numbering); the Framework package version (14.x or 12.x) and TcHmiCreatorVersion
    /// ("[1.12,]", written by every generation since 1.12) are fallbacks.
    /// </summary>
    internal static string? DetectGeneration(string? hmiRecent, string? frameworkVersion, string? creatorVersion)
    {
        if (TryVersion(hmiRecent, out var recent))
        {
            if (recent.Major >= 13) return "14.x";
            if (recent.Major == 1 && recent.Minor >= 12) return "1.12";
            if (recent.Major == 1 && recent.Minor < 12) return "1.10";
        }
        if (TryVersion(frameworkVersion, out var framework))
        {
            if (framework.Major >= 13) return "14.x";
            if (framework.Major == 12) return "1.12";
        }
        if (creatorVersion is not null)
        {
            if (creatorVersion.Contains("1.12", StringComparison.Ordinal)) return "1.12";
            if (creatorVersion.Contains("1.10", StringComparison.Ordinal)) return "1.10";
        }
        return null;
    }

    private static bool TryVersion(string? text, out Version version)
    {
        version = new Version();
        if (text is null)
            return false;
        var core = text.Split('-', '+')[0].Trim();
        if (!core.Contains('.'))
            core += ".0";
        if (Version.TryParse(core, out var parsed))
        {
            version = parsed;
            return true;
        }
        return false;
    }

    /// <summary>An exception as a short message without echoing file content (JSON errors give the position only).</summary>
    internal static string Describe(Exception e) => e switch
    {
        JsonException j => $"not valid JSON (line {(j.LineNumber ?? 0) + 1})",
        XmlException x => $"not valid XML (line {x.LineNumber})",
        _ => e.Message,
    };
}
