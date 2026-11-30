using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>What the ADS edit of a scratch copy did (counts only; no config value is ever returned).</summary>
/// <param name="DisabledTargets">Target systems of other extensions (TcHmiEventLogger TARGET_SYSTEMS) set ENABLED=false.</param>
public sealed record HmiScratchAdsEdit(string? ConfigUrl, int Runtimes, bool Disabled, IReadOnlyList<string> Notes, int DisabledTargets = 0);

/// <summary>
/// Makes a scratch copy of an HMI project that a private engineering server can serve without touching the
/// original or a PLC:
/// <list type="bullet">
/// <item>the project folder without build output, server working folders, IDE backups, links, and without
/// <c>tchmipublish.config.json</c> (publish targets and credentials) and every <c>TcHmiUserManagement.*.json</c>
/// (users and password hashes of each profile, default and remote, and the user storage);</item>
/// <item>only the restored package versions packages.config pins, copied (never linked) at the same relative place
/// as in the original, so the project's relative <c>$schema</c> and package paths keep working, and marked
/// read-only;</item>
/// <item>the ADS extension's runtimes set READ_ONLY, and with noPlc also disabled, in the copy's ADS config;</item>
/// <item>the target systems of every other extension (TcHmiEventLogger's TARGET_SYSTEMS hold the PLC's AMS Net ID;
/// the event logger subscribes to its alarms and confirms them) disabled, with or without noPlc;</item>
/// <item>the SHA-256 of every copied project file (Server/** left out) as the baseline for applying changes back.</item>
/// </list>
/// </summary>
public static class HmiScratchCopier
{
    /// <summary>File names never copied, wherever they are in the project ("*" matches any run of characters).</summary>
    public static readonly IReadOnlyList<string> ExcludedFileNames = ["tchmipublish.config.json", "TcHmiUserManagement.*.json"];

    private static bool NameMatches(string pattern, string name)
    {
        var star = pattern.IndexOf('*');
        if (star < 0)
            return pattern.Equals(name, StringComparison.OrdinalIgnoreCase);
        var prefix = pattern[..star];
        var suffix = pattern[(star + 1)..];
        return name.Length >= prefix.Length + suffix.Length
               && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for a project-relative URL a scratch copy leaves out.</summary>
    public static bool IsExcluded(string url)
    {
        var segments = HmiPaths.ToUrl(url).Split('/');
        if (segments.Take(segments.Length - 1).Any(HmiPaths.IsIgnoredDirectory))
            return true;
        var name = segments[^1];
        return ExcludedFileNames.Any(n => NameMatches(n, name))
               || name.EndsWith(".hmiproj.user", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Copies the project into <c>&lt;store&gt;\&lt;id&gt;</c> and writes the manifest. The copy root must not exist.
    /// </summary>
    /// <exception cref="InvalidOperationException">The id is taken, or the packages the server needs are not restored.</exception>
    public static HmiScratchManifest Copy(HmiScratchStore store, string id, string hmiprojPath, bool noPlc, out HmiScratchAdsEdit ads, CancellationToken ct = default)
    {
        id = HmiScratchStore.ValidateId(id);
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(hmiprojPath))!;
        var copyRoot = store.CopyRootOf(id);
        if (Directory.Exists(copyRoot) || File.Exists(copyRoot))
            throw new InvalidOperationException($"Scratch id '{id}' is taken ({copyRoot}); choose another id or stop that copy first.");
        if (IsInside(store.Root, sourceDirectory) || IsInside(sourceDirectory, copyRoot))
            throw new InvalidOperationException("The project folder and the scratch folder overlap (the copy would land inside the project or the reverse).");
        if (store.FindByProjectDirectory(sourceDirectory) is { } scratch)
            throw new InvalidOperationException($"The project is itself scratch copy '{scratch.Id}'; start a scratch server from the original project.");

        var packages = HmiPackages.Read(sourceDirectory);
        var missing = packages.Packages.Where(p => !p.Restored).Select(p => $"{p.Id} {p.Version}").ToList();
        if (packages.Find(HmiPackages.ServerEngineeringId) is not { Restored: true })
            throw new InvalidOperationException($"The {HmiPackages.ServerEngineeringId} package is not restored, so there is no server to start" +
                                                (missing.Count > 0 ? $" (not restored: {string.Join(", ", missing)})" : "") +
                                                ". Restore the packages first (restore_hmi_packages, or open the project in XAE once).");

        // Keep the relative place of project and packages: copy their common ancestor's layout.
        var ancestor = packages.PackagesFolder is { } folder ? CommonAncestor(sourceDirectory, folder) : Path.GetDirectoryName(sourceDirectory)!;
        if (ancestor is null || Path.GetRelativePath(ancestor, sourceDirectory).StartsWith("..", StringComparison.Ordinal))
            ancestor = Path.GetDirectoryName(sourceDirectory)!;
        var projectCopy = Path.Combine(copyRoot, Path.GetRelativePath(ancestor, sourceDirectory));
        var hmiprojCopy = Path.Combine(projectCopy, Path.GetFileName(hmiprojPath));

        Directory.CreateDirectory(copyRoot);
        // The manifest goes first, so a failed copy can still be deleted by id.
        var manifest = new HmiScratchManifest
        {
            Id = id,
            ProjectName = Path.GetFileNameWithoutExtension(hmiprojPath),
            OriginalProjectDirectory = sourceDirectory,
            OriginalHmiprojPath = Path.GetFullPath(hmiprojPath),
            CopyRoot = copyRoot,
            ProjectDirectory = projectCopy,
            HmiprojPath = hmiprojCopy,
            CreatedUtc = DateTime.UtcNow,
            NoPlc = noPlc,
            Baseline = new Dictionary<string, string>(),
        };
        store.Save(manifest);

        var baseline = new SortedDictionary<string, string>(StringComparer.Ordinal);
        CopyProject(sourceDirectory, projectCopy, sourceDirectory, baseline, ct);

        var copiedPackages = new List<string>();
        if (packages.PackagesFolder is { } packagesFolder)
        {
            var packagesCopy = Path.Combine(copyRoot, Path.GetRelativePath(ancestor, packagesFolder));
            foreach (var package in packages.Packages.Where(p => p.Restored && p.Directory is not null))
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(packagesCopy, Path.GetFileName(package.Directory!));
                CopyTree(package.Directory!, target, readOnly: true, ct);
                copiedPackages.Add(Path.GetFileName(package.Directory!));
            }
        }

        ads = MakeAdsSafe(projectCopy, noPlc);
        var targets = DisableDeviceTargets(projectCopy, out var targetNotes);
        ads = ads with { DisabledTargets = targets, Notes = [.. ads.Notes, .. targetNotes] };
        var solution = Path.Combine(copyRoot, manifest.ProjectName + ".scratch.sln");
        File.WriteAllText(solution, HmiScratchSolution.Generate(manifest.ProjectName, Path.GetRelativePath(copyRoot, hmiprojCopy),
            File.ReadAllText(hmiprojCopy), Guid.NewGuid()));
        manifest = manifest with { Baseline = baseline, Packages = copiedPackages, SolutionPath = solution };
        store.Save(manifest);
        return manifest;
    }

    private static void CopyProject(string source, string target, string projectRoot, SortedDictionary<string, string> baseline, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            var url = HmiPaths.RelativeUrl(projectRoot, entry.FullName);
            if (entry is DirectoryInfo directory)
            {
                if (HmiPaths.IsIgnoredDirectory(directory.Name))
                    continue;
                CopyProject(directory.FullName, Path.Combine(target, directory.Name), projectRoot, baseline, ct);
                continue;
            }
            if (IsExcluded(url))
                continue;
            var destination = Path.Combine(target, entry.Name);
            File.Copy(entry.FullName, destination, overwrite: false);
            File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly);
            if (!IsServerUrl(url))
                baseline[url] = HmiFileText.Hash(File.ReadAllBytes(destination));
        }
    }

    private static void CopyTree(string source, string target, bool readOnly, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo)
            {
                CopyTree(entry.FullName, destination, readOnly, ct);
                continue;
            }
            File.Copy(entry.FullName, destination, overwrite: false);
            if (readOnly)
                File.SetAttributes(destination, File.GetAttributes(destination) | FileAttributes.ReadOnly);
        }
    }

    /// <summary>True for a URL under Server/ (the server configuration, never diffed or applied back).</summary>
    public static bool IsServerUrl(string url)
        => HmiPaths.ToUrl(url).Split('/') is { Length: > 1 } segments && segments[0].Equals("Server", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sets every ADS runtime of the copy READ_ONLY and, with <paramref name="noPlc"/>, ENABLED=false, as span edits of
    /// the ADS extension config (the only Server file a scratch copy changes). Values are never read out.
    /// </summary>
    public static HmiScratchAdsEdit MakeAdsSafe(string projectCopy, bool noPlc)
    {
        var notes = new List<string>();
        var url = HmiServerConfigReader.FindExtensionConfig(projectCopy, "ADS");
        if (url is null)
            return new HmiScratchAdsEdit(null, 0, noPlc, ["The project has no ADS extension config; the server has no ADS runtime to connect to."]);
        var path = HmiPaths.FullPath(projectCopy, url);
        var file = HmiFileText.Read(path);
        var text = SetAdsRuntimeFlags(file.Text, noPlc, out var runtimes);
        if (text != file.Text)
            HmiWriteCoordinator.WriteAtomically(path, file.Encode(text));
        if (runtimes == 0)
            notes.Add("The ADS config lists no runtimes.");
        return new HmiScratchAdsEdit(url, runtimes, noPlc, notes);
    }

    /// <summary>
    /// Sets ENABLED=false on every TARGET_SYSTEMS entry of every config under Server/ other than the ADS extension's
    /// (the event logger keeps the PLC's AMS Net ID there and connects to it itself, not through the ADS extension), as
    /// span edits. Returns how many entries were disabled; no value is read out. A note names (only) an extension
    /// whose config still holds something that looks like a device address (an AMS Net ID or an opc.tcp URL).
    /// </summary>
    public static int DisableDeviceTargets(string projectCopy, out List<string> notes)
    {
        notes = [];
        var server = Path.Combine(projectCopy, "Server");
        if (!Directory.Exists(server))
            return 0;
        var disabled = 0;
        foreach (var path in Directory.EnumerateFiles(server, "*.json", SearchOption.AllDirectories))
        {
            var extension = Path.GetFileName(Path.GetDirectoryName(path)!);
            if (extension.Equals("ADS", StringComparison.OrdinalIgnoreCase))
                continue;
            HmiFileText file;
            try { file = HmiFileText.Read(path); }
            catch (IOException) { continue; }
            if (!file.Text.Contains("TARGET_SYSTEMS", StringComparison.Ordinal) && !LooksLikeDeviceAddress(file.Text))
                continue;
            string text;
            int count;
            try { text = DisableTargetSystems(file.Text, out count); }
            catch (FormatException)
            {
                notes.Add($"Server/{extension}/{Path.GetFileName(path)} could not be parsed; its target systems were not disabled.");
                continue;
            }
            if (text != file.Text)
                HmiWriteCoordinator.WriteAtomically(path, file.Encode(text));
            disabled += count;
            if (count == 0 && LooksLikeDeviceAddress(text))
                notes.Add($"The {extension} extension config holds a device address outside TARGET_SYSTEMS that was left as it is; check that extension before serving the copy.");
        }
        if (disabled > 0)
            notes.Add($"{disabled} extension target system(s) (event logger) disabled in the copy, so the scratch server does not connect to them.");
        return disabled;
    }

    private static bool LooksLikeDeviceAddress(string text)
        => System.Text.RegularExpressions.Regex.IsMatch(text, "\"\\d{1,3}(\\.\\d{1,3}){5}\"|opc\\.tcp://", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The config text with TARGET_SYSTEMS.*.ENABLED=false (added where missing).</summary>
    public static string DisableTargetSystems(string configText, out int targets)
    {
        var json = HmiJsonText.Parse(configText);
        targets = 0;
        if (json.Find("TARGET_SYSTEMS") is not HmiJsonObject list)
            return configText;
        var edits = new List<(int, int, string)>();
        foreach (var member in list.Members)
        {
            if (member.Value is not HmiJsonObject target)
                continue;
            targets++;
            if (target["ENABLED"] is { } node)
            {
                if (node is not HmiJsonScalar { Raw: "false" })
                    edits.Add(HmiJsonText.Replace(node, "false"));
            }
            else
            {
                var indent = string.Concat(Enumerable.Repeat(json.IndentUnit, target.Depth + 1));
                edits.Add((target.Members.Count > 0 ? target.Members[^1].Value.End : target.Start + 1, 0,
                    (target.Members.Count > 0 ? "," : "") + json.NewLine + indent + "\"ENABLED\": false"));
            }
        }
        return edits.Count == 0 ? configText : HmiJsonText.Apply(configText, edits);
    }

    /// <summary>The ADS config text with RUNTIMES.*.READ_ONLY=true and, with noPlc, RUNTIMES.*.ENABLED=false.</summary>
    public static string SetAdsRuntimeFlags(string adsConfigText, bool noPlc, out int runtimes)
    {
        var json = HmiJsonText.Parse(adsConfigText);
        runtimes = 0;
        if (json.Find("RUNTIMES") is not HmiJsonObject list)
            return adsConfigText;
        var edits = new List<(int, int, string)>();
        var nl = json.NewLine;
        var unit = json.IndentUnit;
        foreach (var member in list.Members)
        {
            if (member.Value is not HmiJsonObject runtime)
                continue;
            runtimes++;
            var wanted = new List<(string Key, string Raw)> { ("READ_ONLY", "true") };
            if (noPlc)
                wanted.Add(("ENABLED", "false"));
            var missing = new System.Text.StringBuilder();
            var indent = string.Concat(Enumerable.Repeat(unit, runtime.Depth + 1));
            foreach (var (key, raw) in wanted)
            {
                if (runtime[key] is { } node)
                {
                    if (node is not HmiJsonScalar { Raw: var current } || current != raw)
                        edits.Add(HmiJsonText.Replace(node, raw));
                }
                else
                {
                    missing.Append(runtime.Members.Count > 0 || missing.Length > 0 ? "," : "").Append(nl).Append(indent)
                        .Append(HmiJsonText.Quote(key)).Append(": ").Append(raw);
                }
            }
            if (missing.Length > 0)
                edits.Add((runtime.Members.Count > 0 ? runtime.Members[^1].Value.End : runtime.Start + 1, 0, missing.ToString()));
        }
        return edits.Count == 0 ? adsConfigText : HmiJsonText.Apply(adsConfigText, edits);
    }

    private static bool IsInside(string path, string folder)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(path));
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private static string? CommonAncestor(string a, string b)
    {
        var first = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
        var second = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar);
        var count = 0;
        while (count < first.Length && count < second.Length && first[count].Equals(second[count], StringComparison.OrdinalIgnoreCase))
            count++;
        if (count == 0)
            return null;
        var joined = string.Join(Path.DirectorySeparatorChar, first.Take(count));
        return joined.EndsWith(':') ? joined + Path.DirectorySeparatorChar : joined;
    }
}
