using System.Security.Cryptography;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>One file kept in a trash folder.</summary>
/// <param name="Url">The project-relative path the file had ("Pages/Motors.content").</param>
/// <param name="BackupPath">Where the copy is.</param>
public sealed record HmiTrashedFile(string Url, string BackupPath, long Length, string Sha256);

/// <summary>A backup taken before a delete, rename or move.</summary>
/// <param name="Folder">The trash folder of this operation (holds the files under their project-relative paths and manifest.json).</param>
public sealed record HmiTrashEntry(string Folder, IReadOnlyList<HmiTrashedFile> Files);

/// <summary>
/// Durable backups of HMI files before the IDE removes them from storage. TE2000's <c>DeleteChild</c> deletes the
/// file permanently (no Recycle Bin), so every delete, and every move that deletes the original, copies the files
/// first to <c>%LOCALAPPDATA%\TwinCatMcp\hmi-trash\&lt;timestamp&gt;_&lt;project&gt;_&lt;operation&gt;\</c>: a per-user folder that is
/// not cleaned like %TEMP%. The files keep their project-relative layout, and a manifest records where they came
/// from with their hashes, so a file can be put back by hand. Nothing here deletes a backup.
/// </summary>
public static class HmiTrash
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>%LOCALAPPDATA%\TwinCatMcp\hmi-trash, or the TWINCAT_MCP_HMI_TRASH variable (tests).</summary>
    public static string DefaultRoot =>
        Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_TRASH") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-trash");

    /// <summary>
    /// Copies <paramref name="urls"/> (project-relative files; missing ones are skipped) of the project in
    /// <paramref name="projectDirectory"/> into a new trash folder under <paramref name="root"/> and writes its
    /// manifest. Every copy is read back and hash-checked; any failure throws before the caller removes anything.
    /// </summary>
    public static HmiTrashEntry Backup(string projectDirectory, string projectName, string operation, IEnumerable<string> urls,
        string? root = null, DateTime? now = null)
    {
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        var baseName = $"{stamp}_{Safe(projectName)}_{Safe(operation)}";
        var trashRoot = root ?? DefaultRoot;
        Directory.CreateDirectory(trashRoot);
        var folder = Path.Combine(trashRoot, baseName);
        for (var i = 2; Directory.Exists(folder); i++)
            folder = Path.Combine(trashRoot, $"{baseName}-{i}");
        Directory.CreateDirectory(folder);

        var files = new List<HmiTrashedFile>();
        foreach (var url in urls.Select(HmiPaths.ToUrl).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var source = HmiPaths.FullPath(projectDirectory, url);
            if (!File.Exists(source))
                continue;
            var target = Path.Combine(folder, "files", HmiPaths.ToInclude(url));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: false);
            var original = Hash(source);
            var copy = Hash(target);
            if (original != copy)
                throw new IOException($"The backup of '{url}' does not match the original (hash {copy[..12]} vs {original[..12]}); nothing was removed.");
            files.Add(new HmiTrashedFile(url, target, new FileInfo(target).Length, copy));
        }

        var manifest = new
        {
            Operation = operation,
            Project = projectName,
            ProjectDirectory = projectDirectory,
            Time = (now ?? DateTime.Now).ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            Files = files.Select(f => new { f.Url, f.Length, f.Sha256 }),
            Restore = "Copy files\\<path> back to <ProjectDirectory>\\<path>, then add the item to the project in XAE (Add > Existing Item).",
        };
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest, Json));
        return new HmiTrashEntry(folder, files);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Safe(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(text.Select(c => invalid.Contains(c) || c is ' ' or '/' or '\\' ? '_' : c).ToArray());
        return clean.Length > 40 ? clean[..40] : clean;
    }
}
