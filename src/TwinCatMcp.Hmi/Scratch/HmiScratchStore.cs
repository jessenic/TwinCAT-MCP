using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>
/// What a scratch copy is: where it came from, where it lives, the hashes of the project files when it was made
/// (the baseline <c>apply_hmi_scratch_changes</c> diffs against) and the server this MCP started for it. Kept as
/// <c>mcp-scratch.json</c> in the copy's root folder, next to (not inside) the copied project.
/// </summary>
public sealed record HmiScratchManifest
{
    public required string Id { get; init; }
    public required string ProjectName { get; init; }
    public required string OriginalProjectDirectory { get; init; }
    public required string OriginalHmiprojPath { get; init; }

    /// <summary>The copy's root: %LOCALAPPDATA%\TwinCatMcp\hmi-scratch\&lt;id&gt;.</summary>
    public required string CopyRoot { get; init; }

    public required string ProjectDirectory { get; init; }
    public required string HmiprojPath { get; init; }

    /// <summary>A solution with only the copied HMI project, for opening the copy in an XAE this MCP launches.</summary>
    public string? SolutionPath { get; init; }
    public required DateTime CreatedUtc { get; init; }
    public bool NoPlc { get; init; }

    /// <summary>SHA-256 of every copied project file (project-relative URL), Server/** left out.</summary>
    public required IReadOnlyDictionary<string, string> Baseline { get; init; }

    /// <summary>Restored package folders copied next to the project (Id.Version).</summary>
    public IReadOnlyList<string> Packages { get; init; } = [];

    public int? ServerProcessId { get; init; }
    public DateTime? ServerStartedUtc { get; init; }
    public string? Endpoint { get; init; }
    public int? Port { get; init; }
    public int? ForceAuthPort { get; init; }

    /// <summary>The MCP server process that started the scratch server.</summary>
    public int? OwnerProcessId { get; init; }
}

/// <summary>
/// The scratch copies under <c>%LOCALAPPDATA%\TwinCatMcp\hmi-scratch</c> (per-user ACL): ids, manifests, and the
/// <c>scratch:&lt;id&gt;</c> project spelling the HMI tools accept. A folder there without a manifest is not a scratch
/// copy of this MCP and is never touched.
/// </summary>
public sealed partial class HmiScratchStore(string? root = null)
{
    public const string ManifestFileName = "mcp-scratch.json";
    public const string ProjectPrefix = "scratch:";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-scratch");

    public string Root { get; } = Path.GetFullPath(root ?? DefaultRoot);

    /// <summary>A new id: "s" + UTC time + 4 hex digits.</summary>
    public static string NewId() => $"s{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";

    /// <exception cref="ArgumentException">The id is not 1-48 letters, digits, '-' or '_' starting with a letter or digit.</exception>
    public static string ValidateId(string id)
    {
        var trimmed = id.Trim();
        if (!IdPattern().IsMatch(trimmed))
            throw new ArgumentException($"'{id}' is not a scratch id: use 1-48 letters, digits, '-' or '_', starting with a letter or digit.");
        return trimmed;
    }

    public string CopyRootOf(string id) => Path.Combine(Root, ValidateId(id));

    public HmiScratchManifest? Load(string id)
    {
        var path = Path.Combine(CopyRootOf(id), ManifestFileName);
        if (!File.Exists(path))
            return null;
        return JsonSerializer.Deserialize<HmiScratchManifest>(File.ReadAllText(path), Json);
    }

    public void Save(HmiScratchManifest manifest)
    {
        Directory.CreateDirectory(manifest.CopyRoot);
        var path = Path.Combine(manifest.CopyRoot, ManifestFileName);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Every scratch copy with a readable manifest.</summary>
    public IReadOnlyList<HmiScratchManifest> List()
    {
        if (!Directory.Exists(Root))
            return [];
        var result = new List<HmiScratchManifest>();
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            try
            {
                var name = Path.GetFileName(directory);
                if (IdPattern().IsMatch(name) && Load(name) is { } manifest)
                    result.Add(manifest);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { }
        }
        return result;
    }

    /// <summary>The scratch copy whose project folder is <paramref name="projectDirectory"/>, or null.</summary>
    public HmiScratchManifest? FindByProjectDirectory(string projectDirectory)
    {
        string full;
        try { full = Path.GetFullPath(projectDirectory); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var relative = Path.GetRelativePath(Root, full);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;
        var id = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        try
        {
            var manifest = IdPattern().IsMatch(id) ? Load(id) : null;
            return manifest is not null && HmiPathIdentity.Same(manifest.ProjectDirectory, full) ? manifest : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// For a project argument "scratch:&lt;id&gt;": the copy's .hmiproj path. False for any other argument.
    /// </summary>
    /// <exception cref="ArgumentException">"scratch:" with an unknown id.</exception>
    public bool TryResolveProject(string? project, out string hmiprojPath)
    {
        hmiprojPath = "";
        if (project is null || !project.Trim().StartsWith(ProjectPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var id = project.Trim()[ProjectPrefix.Length..];
        var known = string.Join(", ", List().Select(m => m.Id));
        var manifest = Load(id) ?? throw new ArgumentException(
            $"No scratch copy '{id}'. Known: {(known.Length > 0 ? known : "none")}; start one with start_hmi_scratch_server.");
        hmiprojPath = manifest.HmiprojPath;
        return true;
    }

    /// <summary>
    /// Deletes a scratch copy (clearing the read-only flag of the copied packages first). Only a folder directly
    /// under <see cref="Root"/> that holds a manifest with this id is deleted; links inside are removed, never followed.
    /// </summary>
    public void Delete(string id)
    {
        var copyRoot = CopyRootOf(id);
        var manifest = Load(id) ?? throw new InvalidOperationException($"'{copyRoot}' has no scratch manifest; it is not deleted.");
        if (!string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The manifest in '{copyRoot}' names another id; it is not deleted.");
        ClearReadOnly(new DirectoryInfo(copyRoot));
        Directory.Delete(copyRoot, recursive: true);
    }

    private static void ClearReadOnly(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            if (entry is DirectoryInfo sub)
                ClearReadOnly(sub);
            else if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$")]
    private static partial Regex IdPattern();
}
