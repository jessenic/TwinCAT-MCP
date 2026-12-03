using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>The text of one part (the object itself, or one of its actions, methods, properties, accessors, transitions) as the IDE held it.</summary>
/// <param name="TreePath">Full tree path of the part.</param>
/// <param name="Names">The element names that lead to the part inside its file (owner first); null when the file is unknown.</param>
public sealed record PlcBackupPartText(string TreePath, string? Kind, string? Guid, string? Declaration, string? Implementation,
    IReadOnlyList<string>? Names = null);

/// <summary>What a backup is made of.</summary>
/// <param name="Operation">"write", "delete", "restore" ...</param>
/// <param name="Aspect">For a write: "declaration" or "implementation".</param>
/// <param name="Parts">The object first, then its children.</param>
/// <param name="NativeFile">The object's .TcPOU/.TcGVL/... file on disk, copied as it is.</param>
/// <param name="FileOwner">The object owns its native file (a POU, GVL, DUT), so the file holds the whole object.</param>
/// <param name="ChildNativeFiles">For a folder: the native files of the objects in it, copied so they can be imported by hand.</param>
public sealed record PlcBackupRequest(string Operation, string TreePath, string? ParentTreePath, string? Project, string? Kind, string? Language, string? Guid,
    bool HadUnsavedChanges, IReadOnlyList<string>? UnsavedDocuments, IReadOnlyList<PlcBackupPartText> Parts,
    string? Aspect = null, string? Sha256Before = null, string? NativeFile = null, bool FileOwner = false, IReadOnlyList<string>? Notes = null,
    IReadOnlyList<string>? ChildNativeFiles = null);

/// <summary>A file in a backup folder.</summary>
/// <param name="File">Path relative to the backup folder.</param>
/// <param name="OriginalPath">Where it came from, for copied files.</param>
public sealed record PlcBackupFile(string File, long Bytes, string Sha256, string? OriginalPath = null);

/// <summary>One part in a backup manifest.</summary>
/// <param name="RelativePath">The part's tree path below the object ("" for the object itself, "ActStart", "Value^Get").</param>
/// <param name="DeclarationHash">Hash of the declaration as reads return it (expectedTextHash).</param>
/// <param name="ImplementationHash">Hash of the implementation as reads return it (BodyHash for a graphical body).</param>
public sealed record PlcBackupPart(string TreePath, string RelativePath, string? Kind, string? Language, string? Guid,
    string? DeclarationFile, string? DeclarationHash, string? ImplementationFile, string? ImplementationHash, IReadOnlyList<string>? Names = null);

/// <summary>The manifest.json of a backup folder.</summary>
/// <param name="Format">Always <see cref="PlcBackupStore.FormatName"/>; only folders with it are read, restored or pruned.</param>
/// <param name="Sha256Before">For a write: hash of the written aspect before the write.</param>
/// <param name="Sha256After">For a write: hash read back after the write; null until the write finished.</param>
/// <param name="Outcome">What happened after the backup: "verified", "mismatch", "unknown", "deleted" ...</param>
/// <param name="ChildNativeFiles">For a folder: copies of the native files of the objects in it.</param>
/// <param name="KeepReason">Why pruning must leave the folder alone (the project uses a file in it); null when it may be pruned.</param>
public sealed record PlcBackupManifest(string Format, string Time, string Operation, string TreePath, string? ParentTreePath, string? Project,
    string? Kind, string? Language, string? Guid, bool HadUnsavedChanges, IReadOnlyList<string>? UnsavedDocuments,
    IReadOnlyList<string> Children, IReadOnlyList<PlcBackupPart> Parts, string? Aspect, string? Sha256Before, string? Sha256After, string? Outcome,
    PlcBackupFile? NativeFile, bool FileOwner, PlcBackupFile? PlcOpenExport, IReadOnlyList<string>? Notes, string Restore,
    IReadOnlyList<PlcBackupFile>? ChildNativeFiles = null, string? KeepReason = null);

/// <summary>A backup read back from its folder, with the texts of its parts.</summary>
public sealed record PlcBackup(string Folder, PlcBackupManifest Manifest, IReadOnlyDictionary<string, (string? Declaration, string? Implementation)> Texts)
{
    public (string? Declaration, string? Implementation) TextOf(PlcBackupPart part) => Texts.TryGetValue(part.TreePath, out var t) ? t : (null, null);
}

/// <summary>
/// Durable backups of PLC objects before the IDE changes or deletes them (plan section 2, step 7), modelled on
/// <c>HmiTrash</c>: <c>%LOCALAPPDATA%\TwinCatMcp\plc-backup\&lt;time&gt;_&lt;project&gt;_&lt;object&gt;\</c>, a per-user folder that is
/// not cleaned like %TEMP%. Each backup holds the declaration and implementation of the object and of every child as
/// the IDE held them, a manifest with tree paths, kinds, languages, GUIDs and hashes, and for a delete the native
/// file and a PLCopen export. Every file is read back and compared before the caller goes on. Old backups are pruned
/// by age and count; only folders with this store's manifest are ever removed.
/// </summary>
public sealed class PlcBackupStore
{
    public const string FormatName = "TwinCatMcp.PlcBackup/1";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public PlcBackupStore(string? root = null, int maxAgeDays = 30, int maxCount = 300)
    {
        Root = Path.GetFullPath(string.IsNullOrWhiteSpace(root) ? DefaultRoot : root);
        MaxAgeDays = maxAgeDays;
        MaxCount = maxCount;
    }

    /// <summary>%LOCALAPPDATA%\TwinCatMcp\plc-backup, or the TWINCAT_MCP_PLC_BACKUP variable.</summary>
    public static string DefaultRoot =>
        Environment.GetEnvironmentVariable("TWINCAT_MCP_PLC_BACKUP") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-backup");

    public string Root { get; }

    /// <summary>Backups older than this are pruned (0 or less: never by age).</summary>
    public int MaxAgeDays { get; }

    /// <summary>Only this many backups are kept, newest first (0 or less: no limit).</summary>
    public int MaxCount { get; }

    /// <summary>
    /// Writes a new backup and returns its folder. Throws (IOException, UnauthorizedAccessException) when any file
    /// cannot be written or does not read back the same: the caller then must not change anything.
    /// </summary>
    public string Create(PlcBackupRequest request, DateTime? now = null)
    {
        var time = now ?? DateTime.Now;
        var stamp = time.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var baseName = $"{stamp}_{Safe(request.Project ?? "plc", 30)}_{Safe(request.TreePath.Split('^')[^1], 40)}";
        Directory.CreateDirectory(Root);
        var folder = Path.Combine(Root, baseName);
        for (var i = 2; Directory.Exists(folder); i++)
            folder = Path.Combine(Root, $"{baseName}-{i}");
        Directory.CreateDirectory(folder);

        var parts = new List<PlcBackupPart>();
        for (var index = 0; index < request.Parts.Count; index++)
        {
            var part = request.Parts[index];
            var relative = RelativePath(request.TreePath, part.TreePath);
            var stem = $"{index:00}_{Safe(relative.Length == 0 ? request.TreePath.Split('^')[^1] : relative.Replace('^', '.'), 60)}";
            var language = part.Implementation is null ? null : GraphicalCodeRenderer.LanguageOf(part.Implementation) ?? "ST";
            string? declarationFile = null, implementationFile = null;
            if (part.Declaration is not null)
                declarationFile = WriteChecked(folder, Path.Combine("parts", stem + ".declaration.txt"), part.Declaration);
            if (part.Implementation is not null)
                implementationFile = WriteChecked(folder, Path.Combine("parts", stem + (language == "ST" ? ".implementation.st" : ".implementation.xml")), part.Implementation);
            parts.Add(new PlcBackupPart(part.TreePath, relative, part.Kind, language, part.Guid,
                declarationFile, part.Declaration is null ? null : PlcWriteProtocol.Hash(part.Declaration),
                implementationFile, part.Implementation is null ? null : PlcWriteProtocol.Hash(part.Implementation), part.Names));
        }

        PlcBackupFile? native = null;
        if (request.NativeFile is { } source && File.Exists(source))
        {
            var relative = Path.Combine("native", Path.GetFileName(source));
            var target = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyShared(source, target);
            native = new PlcBackupFile(relative, new FileInfo(target).Length, FileHash(target), Path.GetFullPath(source));
        }

        // The native files of the objects in a folder, each under its own index so equal file names do not collide.
        var children = new List<PlcBackupFile>();
        var childIndex = 0;
        foreach (var childFile in (request.ChildNativeFiles ?? []).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(childFile))
                continue;
            var relative = Path.Combine("native-children", $"{childIndex++:000}", Path.GetFileName(childFile));
            var target = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyShared(childFile, target);
            children.Add(new PlcBackupFile(relative, new FileInfo(target).Length, FileHash(target), childFile));
        }

        var manifest = new PlcBackupManifest(FormatName, time.ToString("o", CultureInfo.InvariantCulture), request.Operation, request.TreePath,
            request.ParentTreePath, request.Project, request.Kind, request.Language, request.Guid, request.HadUnsavedChanges,
            request.UnsavedDocuments is { Count: > 0 } u ? u : null,
            parts.Skip(1).Select(p => p.TreePath).ToList(), parts, request.Aspect, request.Sha256Before, Sha256After: null, Outcome: null,
            native, request.FileOwner, PlcOpenExport: null, request.Notes is { Count: > 0 } n ? n : null,
            Restore: "restore_plc_object_backup with this folder (dry run first). By hand: the parts folder holds each declaration and implementation as the IDE held it.",
            ChildNativeFiles: children.Count > 0 ? children : null);
        WriteManifest(folder, manifest);
        return folder;
    }

    /// <summary>Records a file the caller put into the backup folder afterwards (the PLCopen export of a deleted object).</summary>
    public void AddPlcOpenExport(string folder, string relativeFile)
    {
        var path = Path.Combine(folder, relativeFile);
        var manifest = ReadManifest(folder);
        WriteManifest(folder, manifest with { PlcOpenExport = new PlcBackupFile(relativeFile, new FileInfo(path).Length, FileHash(path)) });
    }

    /// <summary>Adds notes to the manifest (a PLCopen export that failed, I/O variables that a delete may unlink).</summary>
    public void AddNotes(string folder, IEnumerable<string> notes)
    {
        var list = notes.ToList();
        if (list.Count == 0)
            return;
        var manifest = ReadManifest(folder);
        WriteManifest(folder, manifest with { Notes = [.. manifest.Notes ?? [], .. list] });
    }

    /// <summary>
    /// Marks a backup that pruning must never remove, for example because XAE keeps a restored object's file in it.
    /// The note says how to release it: delete the folder by hand once the file is no longer used.
    /// </summary>
    public void Keep(string folder, string reason)
    {
        var manifest = ReadManifest(folder);
        WriteManifest(folder, manifest with { KeepReason = reason });
    }

    /// <summary>Records what happened after the backup was taken. Never throws: the operation is done by then.</summary>
    public void Complete(string folder, string? sha256After, string outcome)
    {
        try
        {
            var manifest = ReadManifest(folder);
            WriteManifest(folder, manifest with { Sha256After = sha256After, Outcome = outcome });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // The backup itself is complete; only the outcome line is missing.
        }
    }

    /// <summary>
    /// Resolves what a caller passed as a backup: a folder under <see cref="Root"/>, or the name of one. Anything
    /// outside the root is refused, so a restore only ever reads what this store wrote.
    /// </summary>
    public string Resolve(string backup)
    {
        if (string.IsNullOrWhiteSpace(backup))
            throw new ArgumentException("Name the backup: the BackupPath a write or delete returned, or its folder name.");
        var candidate = Path.IsPathFullyQualified(backup) ? Path.GetFullPath(backup) : Path.GetFullPath(Path.Combine(Root, backup));
        var root = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) || candidate.Length <= root.Length)
            throw new ArgumentException($"'{backup}' is not a backup folder under '{Root}'.");
        if (candidate.TrimEnd(Path.DirectorySeparatorChar)[root.Length..].Contains(Path.DirectorySeparatorChar))
            throw new ArgumentException($"'{backup}' is inside a backup folder; pass the backup folder itself.");
        if (!File.Exists(Path.Combine(candidate, "manifest.json")))
            throw new ArgumentException($"'{candidate}' has no manifest.json.");
        return candidate;
    }

    /// <summary>Reads a backup and the texts of its parts; every part file must still have the hash in the manifest.</summary>
    public PlcBackup Load(string backup)
    {
        var folder = Resolve(backup);
        var manifest = ReadManifest(folder);
        var texts = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in manifest.Parts)
        {
            var declaration = part.DeclarationFile is null ? null : ReadPart(folder, part.DeclarationFile, part.DeclarationHash);
            var implementation = part.ImplementationFile is null ? null : ReadPart(folder, part.ImplementationFile, part.ImplementationHash);
            texts[part.TreePath] = (declaration, implementation);
        }
        return new PlcBackup(folder, manifest, texts);
    }

    /// <summary>
    /// Operations whose backup is the only copy of an object that is gone from the project (a delete, the object an
    /// import replaced). They are counted apart from the write backups, so a long run of writes never pushes them out.
    /// </summary>
    public static bool HoldsRemovedObject(string operation) => operation is "delete" or "import-replace";

    /// <summary>
    /// Removes backups older than <see cref="MaxAgeDays"/> and, beyond <see cref="MaxCount"/>, the oldest ones. The
    /// count applies to write backups and to backups of removed objects (<see cref="HoldsRemovedObject"/>) apart.
    /// <paramref name="keep"/> and folders marked with <see cref="Keep"/> are never removed. Returns the folders
    /// removed. Never throws.
    /// </summary>
    public IReadOnlyList<string> Prune(DateTime? now = null, string? keep = null)
    {
        var removed = new List<string>();
        if (!Directory.Exists(Root))
            return removed;
        var time = now ?? DateTime.Now;
        List<(string Folder, DateTime Time, bool Removal)> backups;
        try
        {
            backups = Directory.GetDirectories(Root)
                .Select(folder => (Folder: folder, Info: BackupInfo(folder)))
                .Where(b => b.Info is { KeepReason: null })
                .Select(b => (b.Folder, b.Info!.Value.Time, HoldsRemovedObject(b.Info.Value.Operation)))
                .OrderByDescending(b => b.Time)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return removed;
        }

        int writes = 0, removals = 0;
        foreach (var (folder, created, removal) in backups)
        {
            var rank = removal ? removals++ : writes++;
            if (keep is not null && string.Equals(Path.GetFullPath(folder), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                continue;
            var tooOld = MaxAgeDays > 0 && time - created > TimeSpan.FromDays(MaxAgeDays);
            var tooMany = MaxCount > 0 && rank >= MaxCount;
            if (!tooOld && !tooMany)
                continue;
            try
            {
                Directory.Delete(folder, recursive: true);
                removed.Add(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A backup that is open somewhere stays until the next prune.
            }
        }
        return removed;
    }

    /// <summary>The time, operation and keep reason in a folder's manifest, or null when it is not a backup of this store.</summary>
    private static (DateTime Time, string Operation, string? KeepReason)? BackupInfo(string folder)
    {
        try
        {
            var manifest = ReadManifest(folder);
            return DateTime.TryParse(manifest.Time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? (time, manifest.Operation, manifest.KeepReason)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    public static PlcBackupManifest ReadManifest(string folder)
    {
        var path = Path.Combine(folder, "manifest.json");
        var manifest = JsonSerializer.Deserialize<PlcBackupManifest>(File.ReadAllText(path))
                       ?? throw new InvalidDataException($"'{path}' is empty.");
        if (manifest.Format != FormatName)
            throw new InvalidDataException($"'{path}' is not a PLC backup manifest ({manifest.Format}).");
        return manifest;
    }

    private static void WriteManifest(string folder, PlcBackupManifest manifest)
    {
        var path = Path.Combine(folder, "manifest.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, Json), Utf8NoBom);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The part's tree path below the object: "" for the object, "Value^Get" for an accessor.</summary>
    public static string RelativePath(string objectPath, string partPath)
        => partPath.Length > objectPath.Length && partPath.StartsWith(objectPath + "^", StringComparison.OrdinalIgnoreCase)
            ? partPath[(objectPath.Length + 1)..]
            : string.Equals(partPath, objectPath, StringComparison.OrdinalIgnoreCase) ? "" : partPath;

    private static string WriteChecked(string folder, string relative, string text)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8NoBom);
        if (!string.Equals(File.ReadAllText(path, Utf8NoBom), text, StringComparison.Ordinal))
            throw new IOException($"The backup file '{path}' does not read back as written; nothing was changed.");
        return relative;
    }

    private static string ReadPart(string folder, string relative, string? hash)
    {
        var path = Path.GetFullPath(Path.Combine(folder, relative));
        if (!path.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The manifest names '{relative}', which is outside the backup folder.");
        var text = File.ReadAllText(path, Utf8NoBom);
        if (hash is not null && !PlcWriteProtocol.HashMatches(hash, PlcWriteProtocol.Hash(text)))
            throw new InvalidDataException($"'{path}' no longer has the hash in the manifest; it was changed after the backup.");
        return text;
    }

    private static void CopyShared(string source, string target)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
            input.CopyTo(output);
        var bytes = File.ReadAllBytes(target);
        using var again = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var original = new byte[again.Length];
        again.ReadExactly(original);
        if (!bytes.AsSpan().SequenceEqual(original))
            throw new IOException($"The copy of '{source}' does not match the original (the file changed while it was copied); nothing was changed.");
    }

    public static string FileHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Safe(string text, int max)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(text.Select(c => invalid.Contains(c) || c is ' ' or '^' or '/' or '\\' ? '_' : c).ToArray());
        return clean.Length > max ? clean[..max] : clean;
    }
}

/// <summary>What one part of the object holds in the IDE now.</summary>
/// <param name="Exists">The tree path resolves.</param>
/// <param name="ImplementationLanguage">"ST", "FBD", ... or null when the part has no implementation.</param>
public sealed record PlcPartState(string TreePath, bool Exists, string? DeclarationHash, string? ImplementationHash, string? ImplementationLanguage);

/// <summary>One step of a restore plan.</summary>
/// <param name="Action">"Write", "Unchanged", "Missing" or "Refused".</param>
public sealed record PlcRestoreStep(string TreePath, string Aspect, string Action, string? Detail);

/// <summary>How a backup would be restored.</summary>
/// <param name="Route">"bodies", "native-import" or "refused".</param>
/// <param name="Refusal">Why the backup cannot be restored (route "refused").</param>
public sealed record PlcRestorePlan(string Route, string? Refusal, IReadOnlyList<PlcRestoreStep> Steps);

/// <summary>
/// Plans a restore from what the backup holds and what the IDE holds now. An object that still exists gets its
/// declarations and implementations written back through the write pipeline, part by part. A deleted object can only
/// come back by a route the probes have shown to give back the same object: importing its native file
/// (<paramref name="nativeImportProven"/>), and only for an object that owns that file. A missing child of an existing
/// object, or a deleted member, has no proven route and is refused.
/// </summary>
public static class PlcRestorePlanner
{
    public static PlcRestorePlan Plan(PlcBackupManifest manifest, IReadOnlyList<PlcPartState> current, bool nativeImportProven)
    {
        var states = current.ToDictionary(s => s.TreePath, StringComparer.OrdinalIgnoreCase);
        var root = manifest.Parts.FirstOrDefault();
        if (root is null)
            return new PlcRestorePlan("refused", "The backup holds no part of the object.", []);

        var rootExists = states.TryGetValue(root.TreePath, out var rootState) && rootState.Exists;
        if (!rootExists)
        {
            if (manifest.NativeFile is null || !manifest.FileOwner || manifest.ParentTreePath is null)
                return new PlcRestorePlan("refused",
                    $"'{root.TreePath}' no longer exists, and " + RefusalReason(manifest) +
                    "The parts folder of the backup holds its texts; recreate it by hand if it is needed.",
                    manifest.Parts.Select(p => new PlcRestoreStep(p.TreePath, "object", "Refused", "the object is gone")).ToList());
            if (!nativeImportProven)
                return new PlcRestorePlan("refused",
                    $"'{root.TreePath}' no longer exists. Importing its native file is not a proven route on this build, so it is not recreated. " +
                    $"The backup holds the native file ({manifest.NativeFile.File}) and a PLCopen export; import one of them by hand if it is needed.",
                    manifest.Parts.Select(p => new PlcRestoreStep(p.TreePath, "object", "Refused", "the object is gone")).ToList());
            var steps = new List<PlcRestoreStep> { new(root.TreePath, "object", "Write", $"import the native file {manifest.NativeFile.File} under {manifest.ParentTreePath}") };
            steps.AddRange(manifest.Parts.SelectMany(p => AspectsOf(p).Select(a => new PlcRestoreStep(p.TreePath, a, "Write", "compared after the import; written when it differs"))));
            return new PlcRestorePlan("native-import", null, steps);
        }

        var planned = new List<PlcRestoreStep>();
        foreach (var part in manifest.Parts)
        {
            if (!states.TryGetValue(part.TreePath, out var state) || !state.Exists)
            {
                planned.Add(new PlcRestoreStep(part.TreePath, "object", "Missing",
                    "the part no longer exists; no proven route recreates a member, so it is not restored (its texts are in the backup's parts folder)"));
                continue;
            }
            if (part.DeclarationHash is not null)
                planned.Add(Compare(part.TreePath, "declaration", part.DeclarationHash, state.DeclarationHash, null, null));
            if (part.ImplementationHash is not null)
                planned.Add(Compare(part.TreePath, "implementation", part.ImplementationHash, state.ImplementationHash, part.Language, state.ImplementationLanguage));
        }
        return new PlcRestorePlan("bodies", null, planned);
    }

    /// <summary>
    /// Whether a deleted object with this backup could be recreated: only an object that owns its native file, under
    /// a known parent, by the proven native import. A folder or a member (action, method, property, transition) cannot.
    /// </summary>
    public static bool CanRecreate(bool hasNativeFile, bool fileOwner, bool hasParent, bool nativeImportProven)
        => hasNativeFile && fileOwner && hasParent && nativeImportProven;

    private static string RefusalReason(PlcBackupManifest manifest)
    {
        if (manifest.Kind == "Folder")
            return "it is a folder. A folder has no native file, and no route that brings a folder back with the objects in it has been proven. " +
                   (manifest.ChildNativeFiles is { Count: > 0 } files ? $"The backup holds the native files of {files.Count} object(s) in it (native-children); import them by hand. " : "");
        if (manifest.FileOwner)
            return "the backup has no native file to import it from. ";
        return "it is a member of another object (an action, method, property or transition). No route that gives back the same member has been proven, so it is not recreated. ";
    }

    private static IEnumerable<string> AspectsOf(PlcBackupPart part)
    {
        if (part.DeclarationHash is not null) yield return "declaration";
        if (part.ImplementationHash is not null) yield return "implementation";
    }

    private static PlcRestoreStep Compare(string treePath, string aspect, string backupHash, string? currentHash, string? backupLanguage, string? currentLanguage)
    {
        if (currentHash is null)
            return new PlcRestoreStep(treePath, aspect, "Refused", $"the object has no {aspect} now");
        if (PlcWriteProtocol.HashMatches(backupHash, currentHash))
            return new PlcRestoreStep(treePath, aspect, "Unchanged", "already equal to the backup");
        if (backupLanguage is not null && currentLanguage is not null && StorageOf(backupLanguage) != StorageOf(currentLanguage))
            return new PlcRestoreStep(treePath, aspect, "Refused",
                $"the backup holds {backupLanguage} and the object is {currentLanguage} now; a body is never replaced by another language");
        return new PlcRestoreStep(treePath, aspect, "Write", $"current hash {currentHash[..Math.Min(16, currentHash.Length)]}, backup {backupHash[..Math.Min(16, backupHash.Length)]}");
    }

    /// <summary>FBD and LD share one storage format.</summary>
    private static string StorageOf(string language) => language is "FBD" or "LD" ? "NWL" : language;
}
