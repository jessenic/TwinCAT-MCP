using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Symbols;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>A page that could not be read or parsed.</summary>
public sealed record HmiPageError(string Url, string Message);

/// <summary>
/// One HMI project with everything the read-only tools look at, loaded on first use: the project model, the control
/// catalog for its package versions, its pages and the symbols it can bind. A workspace is a snapshot for one tool
/// call; files changed afterwards are not seen.
/// </summary>
public sealed class HmiWorkspace
{
    private readonly Lazy<HmiControlCatalog> _catalog;
    private readonly Lazy<IReadOnlyDictionary<string, HmiMarkupDocument>> _pages;
    private readonly Lazy<HmiSymbolIndex> _symbols;
    private readonly Lazy<HmiSymbolIndex> _allSymbols;
    private readonly Lazy<IReadOnlySet<string>> _adsRuntimes;
    private readonly Lazy<IReadOnlySet<string>> _serverDomains;
    private readonly Lazy<HmiServerConfig?> _serverConfig;
    private readonly List<HmiPageError> _pageErrors = [];
    private readonly List<string> _scanWarnings = [];

    // The page scan walks the project folder on every tool call. Real projects have a few hundred folders; the caps
    // only stop a stray junction target or a copied-in tree from turning one call into a disk crawl.
    internal const int MaxScanDirectories = 5000;
    internal const int MaxScanFiles = 50000;
    internal const int MaxScanDepth = 24;

    private readonly IReadOnlyDictionary<string, string>? _overrides;

    private HmiWorkspace(HmiProject project, IReadOnlyDictionary<string, string>? overrides = null)
    {
        Project = project;
        _overrides = overrides;
        _catalog = new(() => HmiControlCatalog.Load(project.HmiprojPath));
        _pages = new(LoadPages);
        _symbols = new(() => LoadSymbols(includeHidden: false));
        _allSymbols = new(() => LoadSymbols(includeHidden: true));
        _adsRuntimes = new(LoadAdsRuntimes);
        _serverDomains = new(LoadServerDomains);
        _serverConfig = new(LoadServerConfig);
    }

    public static HmiWorkspace Load(string hmiprojPath) => new(HmiProject.Load(hmiprojPath));

    /// <summary>
    /// The same project with one page's text replaced (or added) in memory: what validation sees for an edit that is
    /// not written yet. Nothing on disk changes.
    /// </summary>
    public HmiWorkspace WithPageText(string url, string text)
    {
        var overrides = new Dictionary<string, string>(_overrides ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            [HmiPaths.ToUrl(url)] = text,
        };
        return new HmiWorkspace(Project, overrides);
    }

    public HmiProject Project { get; }
    public HmiControlCatalog Catalog => _catalog.Value;

    /// <summary>Views, contents and user controls by URL ("Pages/Overview.content"), from the .hmiproj items and the disk.</summary>
    public IReadOnlyDictionary<string, HmiMarkupDocument> Pages => _pages.Value;

    public IReadOnlyList<HmiPageError> PageErrors
    {
        get { _ = Pages; return _pageErrors; }
    }

    /// <summary>
    /// Why the page scan stopped early (folder, file or depth cap), if it did. The pages found up to then are still in
    /// <see cref="Pages"/>, so a check over them is incomplete rather than wrong, and a caller should say so.
    /// </summary>
    public IReadOnlyList<string> ScanWarnings
    {
        get { _ = Pages; return _scanWarnings; }
    }

    /// <summary>Mapped symbols from the server configuration, matched to the PLC's TMC files. Hidden server symbols are left out.</summary>
    public HmiSymbolIndex Symbols => _symbols.Value;

    /// <summary>
    /// As <see cref="Symbols"/> but with the hidden server symbols too. Extensions map their own symbols hidden
    /// (TcHmiRecipeManagement.Config, ADS.AdsSync…) and mapped PLC symbols can be hidden as well; a binding to one is
    /// valid, so validation must see them even though a list for picking a binding should not offer them.
    /// </summary>
    public HmiSymbolIndex AllSymbols => _allSymbols.Value;

    /// <summary>
    /// The project's ADS runtime names ("PLC1"): RUNTIMES of the server's ADS config, the RootNamespace of each TMC
    /// file and the runtime of every mapped ADS symbol. A server symbol whose first segment is one of these is a PLC
    /// symbol; anything else (TcHmiRecipeManagement.Config, TcHmiEventLogger…, server built-ins) belongs to a server
    /// extension and cannot be checked against the PLC.
    /// </summary>
    public IReadOnlySet<string> AdsRuntimes => _adsRuntimes.Value;

    /// <summary>
    /// First segments that belong to a server extension rather than the PLC: the extensions in the server config,
    /// the DOMAIN of every mapped symbol and the first segment of every mapped non-ADS symbol (TcHmiRecipeManagement,
    /// ADS, TcHmiEventLogger…), minus the <see cref="AdsRuntimes"/>. A binding rooted at one of these is the extension's
    /// business; a dotted binding rooted at neither (an old runtime name, another server's prefix) is simply broken.
    /// </summary>
    public IReadOnlySet<string> ServerDomains => _serverDomains.Value;

    /// <summary>Page files are .view, .content and .usercontrol.</summary>
    public static bool IsPage(string path)
        => path.EndsWith(".view", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".content", StringComparison.OrdinalIgnoreCase)
           || path.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase);

    /// <summary>A page by URL or relative path; null when it is not a page of this project.</summary>
    public HmiMarkupDocument? FindPage(string urlOrPath)
    {
        var url = HmiPaths.ToUrl(urlOrPath);
        return Pages.TryGetValue(url, out var page) ? page
            : Pages.FirstOrDefault(p => p.Key.Equals(url, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private IReadOnlyDictionary<string, HmiMarkupDocument> LoadPages()
    {
        // The .hmiproj lists what the IDE knows; pages that are only on disk are still served, so they count too.
        var urls = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var linked = 0;
        foreach (var item in Project.Items.Where(i => i.Exists && IsPage(i.Url)))
        {
            // The scan below does not follow links, and a page the .hmiproj names behind one is just as foreign.
            if (IsBehindLink(Project.Directory, item.Url))
                linked++;
            else
                urls.Add(item.Url);
        }
        if (linked > 0)
            _scanWarnings.Add($"{linked} page(s) listed in the .hmiproj lie behind a junction or symbolic link inside the project folder and were not read.");
        foreach (var file in EnumeratePageFiles(Project.Directory, _scanWarnings))
            urls.Add(HmiPaths.RelativeUrl(Project.Directory, file));

        var pages = new Dictionary<string, HmiMarkupDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls)
        {
            try { pages[url] = HmiMarkupDocument.Load(HmiPaths.FullPath(Project.Directory, url)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { _pageErrors.Add(new HmiPageError(url, ex.Message)); }
        }
        foreach (var (url, text) in _overrides ?? new Dictionary<string, string>())
        {
            var key = pages.Keys.FirstOrDefault(k => k.Equals(url, StringComparison.OrdinalIgnoreCase)) ?? url;
            _pageErrors.RemoveAll(e => e.Url.Equals(key, StringComparison.OrdinalIgnoreCase));
            try { pages[key] = HmiMarkupDocument.Parse(text, HmiPaths.FullPath(Project.Directory, key)); }
            catch (InvalidDataException ex) { pages.Remove(key); _pageErrors.Add(new HmiPageError(key, ex.Message)); }
        }
        return pages;
    }

    /// <summary>
    /// True when the file at <paramref name="url"/>, or a folder between it and <paramref name="directory"/>, is a
    /// junction or symbolic link, i.e. the file physically lives outside the project although its path is inside.
    /// </summary>
    internal static bool IsBehindLink(string directory, string url)
    {
        string current;
        try { current = HmiPaths.FullPath(directory, url); }
        catch (ArgumentException) { return false; }  // outside the project: loading it reports that
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        try
        {
            while (current.Length > root.Length && current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    return true;
                current = Path.GetDirectoryName(current) ?? "";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>
    /// Page files under the project folder. Junctions and symbolic links are not followed: <see cref="HmiPaths.RelativeUrl"/>
    /// only checks containment by path, so a page behind a link inside the project would be read as a project page
    /// although it lives elsewhere, and a link to a large tree would make every tool walk it. The walk stops after
    /// <paramref name="maxDirectories"/> folders or <paramref name="maxFiles"/> files, does not go deeper than
    /// <paramref name="maxDepth"/> levels, and says so in <paramref name="warnings"/>.
    /// </summary>
    internal static List<string> EnumeratePageFiles(string directory, List<string> warnings,
        int maxDirectories = MaxScanDirectories, int maxFiles = MaxScanFiles, int maxDepth = MaxScanDepth)
    {
        var found = new List<string>();
        var pending = new Stack<(string Path, int Depth)>([(directory, 0)]);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        int directories = 0, files = 0, tooDeep = 0;
        while (pending.Count > 0)
        {
            if (++directories > maxDirectories)
            {
                warnings.Add($"Stopped scanning for pages after {maxDirectories} folders; pages in the remaining folders are not included.");
                break;
            }
            var (current, depth) = pending.Pop();
            List<string> entries, folders;
            try
            {
                entries = Directory.EnumerateFiles(current, "*", options).ToList();
                folders = Directory.EnumerateDirectories(current, "*", options).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            files += entries.Count;
            if (files > maxFiles)
            {
                warnings.Add($"Stopped scanning for pages after {maxFiles} files; pages in the remaining folders are not included.");
                break;
            }
            found.AddRange(entries.Where(IsPage));
            foreach (var folder in folders.Where(f => !HmiPaths.IsIgnoredDirectory(Path.GetFileName(f))))
            {
                if (depth + 1 > maxDepth)
                    tooDeep++;
                else
                    pending.Push((folder, depth + 1));
            }
        }
        if (tooDeep > 0)
            warnings.Add($"{tooDeep} folder(s) deeper than {maxDepth} levels were not scanned for pages.");
        return found;
    }

    private HmiServerConfig? LoadServerConfig()
    {
        try { return HmiServerConfigReader.Read(Project.Directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    private IReadOnlySet<string> LoadServerDomains()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in _serverConfig.Value?.Extensions ?? [])
            names.Add(extension.Name);
        foreach (var entry in AllSymbols.Entries.Where(e => e.Mapped))
        {
            if (entry.Domain is { Length: > 0 } domain)
                names.Add(domain);
            // "TcHmiRecipeManagement.Config" mapped by an extension: its first segment names that extension.
            if (entry.Runtime is null && entry.Name.Contains('.'))
                names.Add(HmiAnalysisText.RootName(entry.Name));
        }
        names.RemoveWhere(AdsRuntimes.Contains);
        return names;
    }

    private IReadOnlySet<string> LoadAdsRuntimes()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Project.Properties.TmcFiles)
            if (!string.IsNullOrEmpty(file.RootNamespace))
                names.Add(file.RootNamespace);
        foreach (var runtime in _serverConfig.Value?.AdsRuntimes ?? [])
            names.Add(runtime.Name);
        // A mapped ADS symbol names its runtime in its MAPPING even when the ADS config above is missing.
        foreach (var entry in AllSymbols.Entries)
            if (entry.Mapped && entry.Runtime is { Length: > 0 } runtime)
                names.Add(runtime);
        return names;
    }

    private HmiSymbolIndex LoadSymbols(bool includeHidden)
    {
        // A missing or unreadable server config becomes an issue on the index, so tools can say why nothing is mapped.
        var read = HmiMappedSymbols.ReadWithIssues(Project.Directory);
        var mapped = read.Symbols;

        var tmc = new List<HmiTmcSymbols>();
        foreach (var file in Project.Properties.TmcFiles.Where(f => f.Exists && !string.IsNullOrEmpty(f.RootNamespace)))
        {
            try { tmc.Add(HmiTmcSymbols.Load(file.FullPath, file.RootNamespace!)); }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException or InvalidDataException) { }
        }
        return HmiSymbolIndex.Build(mapped: mapped, tmcFiles: tmc, includeHidden: includeHidden, issues: read.Issues);
    }
}
