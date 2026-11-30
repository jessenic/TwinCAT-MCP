using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Scratch;

public enum HmiScratchChangeKind
{
    Added,
    Modified,
    Deleted,
}

/// <summary>One project file that differs between a scratch copy and its baseline.</summary>
/// <param name="OriginalChanged">
/// The original project's file is no longer what was copied (a Modified or Deleted file has another hash, or an
/// Added file now exists there): applying it would overwrite someone else's work, so it is refused.
/// </param>
public sealed record HmiScratchChange(
    string Url,
    HmiScratchChangeKind Kind,
    HmiFileClass Class,
    string? BaselineHash,
    string? CopyHash,
    string? OriginalHash,
    bool OriginalChanged)
{
    /// <summary>
    /// The original already has exactly the copy's version (the change was applied with apply_hmi_scratch_changes,
    /// or made there too): nothing is left to apply, and the copy holds no unapplied work for this file.
    /// </summary>
    public bool InOriginal => Kind == HmiScratchChangeKind.Deleted ? OriginalHash is null : CopyHash == OriginalHash;
}

/// <summary>
/// Compares a scratch copy with the baseline hashes taken when it was made, and the original project with the same
/// baseline. Server/**, build output, packages, generated preview pages, engineering.html and the IDE-generated
/// tchmi.project.Schema.json are never part of the diff.
/// </summary>
public static class HmiScratchDiff
{
    /// <summary>True for a URL that is never applied back from a scratch copy.</summary>
    public static bool IsIgnored(string url)
    {
        var name = HmiPaths.ToUrl(url).Split('/')[^1];
        return HmiScratchCopier.IsServerUrl(url)
               || HmiScratchCopier.IsExcluded(url)
               || name.Equals(HmiScratchStore.ManifestFileName, StringComparison.OrdinalIgnoreCase)
               || name.Equals("engineering.html", StringComparison.OrdinalIgnoreCase)
               || name.Equals("tchmi.project.Schema.json", StringComparison.OrdinalIgnoreCase)
               || HmiPreviewPageGenerator.IsGeneratedFileName(name)
               || (name.StartsWith("liveview_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<HmiScratchChange> Compute(HmiScratchManifest manifest)
    {
        var copy = Hashes(manifest.ProjectDirectory);
        var changes = new List<HmiScratchChange>();
        foreach (var (url, hash) in copy)
        {
            manifest.Baseline.TryGetValue(url, out var baseline);
            if (baseline == hash)
                continue;
            var original = HashOf(manifest.OriginalProjectDirectory, url);
            var kind = baseline is null ? HmiScratchChangeKind.Added : HmiScratchChangeKind.Modified;
            var originalChanged = kind == HmiScratchChangeKind.Added ? original is not null : original != baseline;
            changes.Add(new HmiScratchChange(url, kind, HmiPathPolicy.Classify(url), baseline, hash, original, originalChanged));
        }
        foreach (var (url, baseline) in manifest.Baseline)
        {
            if (copy.ContainsKey(url) || IsIgnored(url))
                continue;
            var original = HashOf(manifest.OriginalProjectDirectory, url);
            changes.Add(new HmiScratchChange(url, HmiScratchChangeKind.Deleted, HmiPathPolicy.Classify(url), baseline, null, original, original != baseline));
        }
        return changes.OrderBy(c => c.Url, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, string> Hashes(string projectDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Stack<string>([projectDirectory]);
        while (pending.Count > 0)
        {
            foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (entry is DirectoryInfo directory)
                {
                    if (!HmiPaths.IsIgnoredDirectory(directory.Name))
                        pending.Push(directory.FullName);
                    continue;
                }
                var url = HmiPaths.RelativeUrl(projectDirectory, entry.FullName);
                if (!IsIgnored(url))
                    result[url] = HmiFileText.Hash(File.ReadAllBytes(entry.FullName));
            }
        }
        return result;
    }

    private static string? HashOf(string projectDirectory, string url)
    {
        var path = HmiPaths.FullPath(projectDirectory, url);
        return File.Exists(path) ? HmiFileText.Hash(File.ReadAllBytes(path)) : null;
    }
}
