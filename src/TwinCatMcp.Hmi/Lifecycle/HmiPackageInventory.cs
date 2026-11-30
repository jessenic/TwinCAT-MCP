using System.Xml.Linq;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>A NuGet package source from a NuGet.Config (name and location only; credentials are never read).</summary>
/// <param name="Source">
/// The location to show: a folder, or a feed URL with any credentials in it removed (user info, query string,
/// <c>/auth/&lt;key&gt;/</c> segments; see <see cref="HmiPackageInventory.RedactSource"/>).
/// </param>
/// <param name="IsLocal">A folder (or file share) rather than an http(s) feed.</param>
/// <param name="Exists">For a local source: the folder exists.</param>
/// <param name="ConfigFile">The NuGet.Config that declares it.</param>
public sealed record HmiNuGetSource(string Name, string Source, bool IsLocal, bool Exists, bool Enabled, string ConfigFile)
{
    /// <summary>The location as configured, for the IDE call only; never printed (it may carry a token).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Location { get; init; } = Source;
}

/// <summary>One pinned package with what is available for it without going online.</summary>
/// <param name="LocalVersions">Versions found in local sources, the solution's Packages folder and the NuGet global cache, newest first.</param>
/// <param name="NewerLocal">The newest local version above the pinned one, if any.</param>
public sealed record HmiPackageStatus(
    string Id,
    string Version,
    bool Restored,
    bool DevelopmentDependency,
    IReadOnlyList<string> LocalVersions,
    string? NewerLocal);

/// <summary>What manage_hmi_packages action=list reports.</summary>
public sealed record HmiPackageInventoryReport(
    string? PackagesConfig,
    string? PackagesFolder,
    string? FrameworkVersion,
    bool RestoreNeeded,
    IReadOnlyList<HmiPackageStatus> Packages,
    IReadOnlyList<HmiNuGetSource> Sources,
    IReadOnlyList<string> Skew,
    IReadOnlyList<string> Issues);

/// <summary>
/// Package state of an HMI project from the files alone: packages.config and its restore state, the package
/// sources the NuGet.Config files configure (read through an allow-list: <c>packageSources</c> and
/// <c>disabledPackageSources</c> only, never <c>packageSourceCredentials</c> or <c>apikeys</c>), which versions each
/// package has in local sources and caches (TE2000's offline feed, C:\ProgramData\Beckhoff\NuGetPackages, is a
/// local source), and version skew between packages of one release line.
/// </summary>
public static class HmiPackageInventory
{
    /// <summary>
    /// Builds the report. <paramref name="userConfigFiles"/> replaces the user-level NuGet.Config in tests;
    /// <paramref name="globalPackagesFolder"/> replaces %USERPROFILE%\.nuget\packages.
    /// </summary>
    public static HmiPackageInventoryReport Read(string projectDirectory, IReadOnlyList<string>? userConfigFiles = null, string? globalPackagesFolder = null)
    {
        var set = HmiPackages.Read(projectDirectory);
        var issues = new List<string>();
        if (set.Error is { } error)
            issues.Add(error);
        if (set.PackagesConfigPath is null)
            issues.Add("The project has no packages.config.");
        var sources = ReadSources(set.ProjectDirectory, userConfigFiles ?? DefaultUserConfigFiles(), issues);
        var global = globalPackagesFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        var statuses = set.Packages.Select(p =>
        {
            var versions = LocalVersions(p.Id, sources.Where(s => s.IsLocal && s.Exists && s.Enabled).Select(s => s.Source), set.PackagesFolder, global);
            var newer = versions.Where(v => Compare(v, p.Version) > 0).OrderByDescending(v => v, VersionComparer).FirstOrDefault();
            return new HmiPackageStatus(p.Id, p.Version, p.Restored, p.DevelopmentDependency, versions, newer);
        }).ToList();
        return new HmiPackageInventoryReport(set.PackagesConfigPath, set.PackagesFolder, set.FrameworkVersion, set.RestoreNeeded, statuses, sources, Skew(set.Packages), issues);
    }

    /// <summary>The user-level NuGet.Config (%APPDATA%\NuGet\NuGet.Config).</summary>
    public static IReadOnlyList<string> DefaultUserConfigFiles()
        => [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet", "NuGet.Config")];

    /// <summary>
    /// Package sources as NuGet resolves them for a project: NuGet.Config files from the project folder up to the
    /// drive root (nearest first), then the user-level file. A &lt;clear/&gt; stops inheritance from the files after it.
    /// </summary>
    public static IReadOnlyList<HmiNuGetSource> ReadSources(string projectDirectory, IReadOnlyList<string> userConfigFiles, List<string>? issues = null)
    {
        var files = new List<string>();
        for (var dir = new DirectoryInfo(projectDirectory); dir is not null; dir = dir.Parent)
        {
            foreach (var name in new[] { "NuGet.Config", "nuget.config", "NuGet.config" })
            {
                var path = Path.Combine(dir.FullName, name);
                if (File.Exists(path) && !files.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    files.Add(path);
                    break;
                }
            }
        }
        files.AddRange(userConfigFiles.Where(File.Exists).Where(f => !files.Contains(f, StringComparer.OrdinalIgnoreCase)));

        var sources = new List<HmiNuGetSource>();
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            XElement? root;
            try { root = XDocument.Load(file).Root; }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
            {
                issues?.Add($"{file} could not be read: {ex.Message}");
                continue;
            }
            if (root is null)
                continue;
            foreach (var add in root.Element("disabledPackageSources")?.Elements("add") ?? [])
                if ((string?)add.Attribute("key") is { } key && string.Equals((string?)add.Attribute("value"), "true", StringComparison.OrdinalIgnoreCase))
                    disabled.Add(key);
            var section = root.Element("packageSources");
            if (section is null)
                continue;
            var stop = false;
            foreach (var element in section.Elements())
            {
                if (element.Name.LocalName == "clear")
                {
                    stop = true;
                    continue;
                }
                if (element.Name.LocalName != "add" || (string?)element.Attribute("key") is not { Length: > 0 } name || (string?)element.Attribute("value") is not { Length: > 0 } value)
                    continue;
                if (sources.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var location = Environment.ExpandEnvironmentVariables(value);
                var isLocal = !Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.IsFile || uri.IsUnc;
                if (isLocal && !Path.IsPathRooted(location))
                    location = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, location));
                sources.Add(new HmiNuGetSource(name, isLocal ? location : RedactSource(value), isLocal, isLocal && Directory.Exists(location), true, file) { Location = isLocal ? location : value });
            }
            if (stop)
                break;
        }
        return sources.Select(s => s with { Enabled = !disabled.Contains(s.Name) }).ToList();
    }

    /// <summary>
    /// A package source location safe to print: for an http(s) URL without user info ("https://user:token@host/…"),
    /// query string and fragment, and with the key after an "/auth/" segment (MyGet-style pre-authenticated feeds)
    /// replaced by "***". Anything that is not an absolute URL is returned as it is (a folder path).
    /// </summary>
    public static string RedactSource(string source)
    {
        if (!Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri) || uri.IsFile || uri.IsUnc)
            return source;
        var builder = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
        var segments = builder.Path.Split('/');
        for (var i = 0; i + 1 < segments.Length; i++)
            if (segments[i].Equals("auth", StringComparison.OrdinalIgnoreCase) && segments[i + 1].Length > 0)
                segments[i + 1] = "***";
        builder.Path = string.Join('/', segments);
        var text = builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return text;
    }

    /// <summary>Versions of <paramref name="id"/> in local feeds (flat .nupkg files or id/version folders), Packages and the global cache.</summary>
    internal static IReadOnlyList<string> LocalVersions(string id, IEnumerable<string> localSources, string? packagesFolder, string? globalFolder)
    {
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in localSources)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(source, id + ".*.nupkg"))
                    if (VersionAfter(Path.GetFileNameWithoutExtension(file), id) is { } v)
                        versions.Add(v);
                var nested = Path.Combine(source, id);
                if (Directory.Exists(nested))
                    foreach (var dir in Directory.EnumerateDirectories(nested))
                        if (IsVersion(Path.GetFileName(dir)))
                            versions.Add(Path.GetFileName(dir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (packagesFolder is not null && Directory.Exists(packagesFolder))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(packagesFolder, id + ".*"))
                    if (VersionAfter(Path.GetFileName(dir), id) is { } v)
                        versions.Add(v);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (globalFolder is not null)
        {
            var cached = Path.Combine(globalFolder, id.ToLowerInvariant());
            try
            {
                if (Directory.Exists(cached))
                    foreach (var dir in Directory.EnumerateDirectories(cached))
                        if (IsVersion(Path.GetFileName(dir)))
                            versions.Add(Path.GetFileName(dir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return versions.OrderByDescending(v => v, VersionComparer).ToList();
    }

    /// <summary>"14.4.1" from "Beckhoff.TwinCAT.HMI.PDFViewer.14.4.1" for id "Beckhoff.TwinCAT.HMI.PDFViewer"; null for another id that only starts the same.</summary>
    internal static string? VersionAfter(string name, string id)
    {
        if (!name.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = name[(id.Length + 1)..];
        return IsVersion(rest) ? rest : null;
    }

    private static bool IsVersion(string text)
        => text.Length > 0 && char.IsDigit(text[0]) && System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?$");

    /// <summary>
    /// Packages of one release line (same major version, e.g. the 14.x client packages or the 22.x server packages)
    /// pinned at different minor versions, and client packages newer than the Framework.
    /// </summary>
    internal static IReadOnlyList<string> Skew(IReadOnlyList<HmiPackage> packages)
    {
        var notes = new List<string>();
        var beckhoff = packages.Where(p => p.Id.StartsWith("Beckhoff.TwinCAT.HMI.", StringComparison.OrdinalIgnoreCase)).ToList();
        var framework = beckhoff.FirstOrDefault(p => p.Id.Equals(HmiPackages.FrameworkId, StringComparison.OrdinalIgnoreCase));
        foreach (var group in beckhoff.GroupBy(p => Major(p.Version)).Where(g => g.Key is not null))
        {
            var minors = group.Select(p => MajorMinor(p.Version)).Distinct().ToList();
            if (minors.Count > 1)
                notes.Add($"{group.Key}.x packages are pinned at different versions: {string.Join(", ", group.Select(p => $"{Short(p.Id)} {p.Version}"))}.");
        }
        if (framework is not null)
            foreach (var p in beckhoff.Where(p => p != framework && Major(p.Version) == Major(framework.Version) && Compare(MajorMinor(p.Version), MajorMinor(framework.Version)) > 0))
                notes.Add($"{Short(p.Id)} {p.Version} is newer than the Framework {framework.Version}; controls may use framework features the pinned Framework does not have.");
        return notes;

        static string Short(string id) => id.StartsWith("Beckhoff.TwinCAT.HMI.", StringComparison.OrdinalIgnoreCase) ? id["Beckhoff.TwinCAT.HMI.".Length..] : id;
    }

    private static string? Major(string version) => version.Split('.')[0] is { Length: > 0 } m && char.IsDigit(m[0]) ? m : null;
    private static string MajorMinor(string version) => string.Join('.', version.Split('-')[0].Split('.').Take(2));

    /// <summary>Numeric comparison of dotted versions; a pre-release suffix sorts before the release.</summary>
    public static int Compare(string a, string b)
    {
        var (pa, sa) = Split(a);
        var (pb, sb) = Split(b);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y)
                return x.CompareTo(y);
        }
        if (sa == sb)
            return 0;
        if (sa is null)
            return 1;
        if (sb is null)
            return -1;
        return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);

        static (long[] Parts, string? Suffix) Split(string v)
        {
            var dash = v.IndexOf('-');
            var core = dash >= 0 ? v[..dash] : v;
            return (core.Split('.').Select(p => long.TryParse(p, out var n) ? n : 0).ToArray(), dash >= 0 ? v[(dash + 1)..] : null);
        }
    }

    private static readonly IComparer<string> VersionComparer = Comparer<string>.Create(Compare);
}
