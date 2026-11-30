using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Files;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// Files mode as the item host of delete_hmi_item and rename_hmi_item: no IDE, so the files are moved, copied and
/// recycled here and the registries (.hmiproj, tchmiconfig.json, tsconfig files) are edited as TE2000 edits them
/// (<see cref="HmiFilesItemRegistry"/>). Each call is one transaction: the registries are written first, then the
/// files change; a failure undoes what this call did (<see cref="HmiFilesTransaction"/>). Removed originals go to
/// the Recycle Bin (the tool has already backed them up to hmi-trash). There are no tabs, and nothing to resync or save.
/// </summary>
internal sealed class HmiFilesItemHost : IHmiItemHost
{
    /// <summary>Sends files to the Recycle Bin; returns null or why not. Replaceable in tests.</summary>
    public Func<IReadOnlyList<string>, string?> Recycle { get; init; } = HmiRecycleBin.Send;

    /// <summary>Paths that were deleted permanently because their drive has no Recycle Bin (reported by the tool).</summary>
    public List<string> DeletedPermanently { get; } = [];

    /// <summary>What the last call wrote (registries, copies), for the tool's file report.</summary>
    public List<HmiFileChange> Written { get; } = [];

    private static string HmiprojPath(string projectDirectory)
        => Directory.EnumerateFiles(projectDirectory, "*.hmiproj").FirstOrDefault()
           ?? throw new InvalidOperationException($"No .hmiproj in {projectDirectory}.");

    public Task<HmiIdeDeleteOutcome> DeleteAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, CancellationToken ct)
    {
        var url = HmiPaths.ToUrl(include);
        var full = HmiPaths.FullPath(projectDirectory, url);
        var isFolder = Directory.Exists(full);
        var files = new List<string> { url };
        files.AddRange(dependentIncludes.Select(HmiPaths.ToUrl));
        if (isFolder)
            files.AddRange(Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories).Select(f => HmiPaths.RelativeUrl(projectDirectory, f)));
        var plan = HmiFilesItemRegistry.PlanRemove(projectDirectory, HmiprojPath(projectDirectory), files, isFolder ? url : null);

        var transaction = new HmiFilesTransaction();
        Written.Clear();
        try { transaction.Write(plan); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var left = transaction.RollBack();
            throw new InvalidOperationException($"the registries could not be written ({ex.Message}); " +
                                                (left.Count == 0 ? "nothing was changed." : $"these could not be put back: {string.Join(", ", left)}."));
        }
        // The item itself: one shell operation for the main file and its dependents (or the folder).
        var targets = isFolder ? [full] : new[] { url }.Concat(dependentIncludes.Select(HmiPaths.ToUrl))
            .Select(u => HmiPaths.FullPath(projectDirectory, u)).Where(File.Exists).ToList();
        // Every file the shell may remove (a folder's whole content): the registries are put back only when all of
        // them are still there. A folder that still exists may have lost some of its files already.
        var present = files.Select(u => HmiPaths.FullPath(projectDirectory, u)).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var problem = Remove(targets);
        if (problem is not null && targets.All(t => File.Exists(t) || Directory.Exists(t)) && present.All(File.Exists))
        {
            var left = transaction.RollBack();
            throw new InvalidOperationException($"{problem}; the registry changes were undone" +
                                                (left.Count == 0 ? " and nothing was deleted." : $", except {string.Join(", ", left)}."));
        }
        Report(transaction);
        return Task.FromResult(new HmiIdeDeleteOutcome(true, [], null, problem is null ? null : $"Files mode: {problem}; some files may still be on disk."));
    }

    public Task<HmiIdeMoveOutcome> RenameAsync(string projectDirectory, string include, string newInclude, HmiConfigChange? config, CancellationToken ct)
    {
        var oldUrl = HmiPaths.ToUrl(include);
        var newUrl = HmiPaths.ToUrl(newInclude);
        var hmiproj = HmiprojPath(projectDirectory);
        // The dependents the IDE renames with the item (.usercontrol.json, .function.json) and, for a script, its
        // compiled output, all renamed by replacing the old file stem.
        var moves = new List<(string Old, string New)> { (oldUrl, newUrl) };
        var oldStem = Stem(oldUrl);
        var newStem = Stem(newUrl);
        var project = HmiProjectFileText.Parse(HmiFileText.Read(hmiproj).Text);
        foreach (var dependent in project.Items
                     .Where(e => project.Metadata(e).Any(m => m.Key == "DependentUpon" && HmiProjectFileText.SameInclude(m.Value, include)))
                     .Select(e => HmiPaths.ToUrl(e.Include)))
            if (dependent.StartsWith(oldStem, StringComparison.OrdinalIgnoreCase))
                moves.Add((dependent, newStem + dependent[oldStem.Length..]));
        var generated = new List<(string Old, string New)>();
        if (oldUrl.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            foreach (var extension in new[] { ".js", ".js.map", ".d.ts" })
                if (File.Exists(HmiPaths.FullPath(projectDirectory, oldStem + extension)) && !File.Exists(HmiPaths.FullPath(projectDirectory, newStem + extension)))
                    generated.Add((oldStem + extension, newStem + extension));

        var plan = HmiFilesItemRegistry.PlanRename(projectDirectory, hmiproj, moves, config?.StartupView, config?.LoginPage, inPlace: true);
        var transaction = new HmiFilesTransaction();
        Written.Clear();
        try
        {
            transaction.Write(plan);
            foreach (var (from, to) in moves.Concat(generated))
            {
                var source = HmiPaths.FullPath(projectDirectory, from);
                if (File.Exists(source))
                    transaction.Move(source, HmiPaths.FullPath(projectDirectory, to), to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var left = transaction.RollBack();
            throw new InvalidOperationException($"the rename failed ({ex.Message}); " +
                                                (left.Count == 0 ? "everything was put back." : $"these could not be put back: {string.Join(", ", left)}."));
        }
        Report(transaction);
        return Task.FromResult(new HmiIdeMoveOutcome(true, false, NewFolders(transaction, projectDirectory), config?.StartupView, null));
    }

    public Task<HmiIdeMoveOutcome> MoveAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, string newInclude,
        string stagedFile, IReadOnlyList<string> stagedDependents, HmiConfigChange? config, CancellationToken ct)
    {
        var oldUrl = HmiPaths.ToUrl(include);
        var newUrl = HmiPaths.ToUrl(newInclude);
        var newFolder = Path.GetDirectoryName(newUrl)?.Replace('\\', '/') ?? "";
        string Sibling(string file) => newFolder.Length == 0 ? Path.GetFileName(file) : newFolder + "/" + Path.GetFileName(file);
        // The staged copies carry the new names (and, for a function, the new name in their text).
        var copies = new List<(string Staged, string Url)> { (stagedFile, newUrl) };
        copies.AddRange(stagedDependents.Select(s => (s, Sibling(s))));
        var moves = new List<(string Old, string New)> { (oldUrl, newUrl) };
        moves.AddRange(dependentIncludes.Select(HmiPaths.ToUrl).Zip(copies.Skip(1).Select(c => c.Url)));
        var plan = HmiFilesItemRegistry.PlanRename(projectDirectory, HmiprojPath(projectDirectory), moves, config?.StartupView, config?.LoginPage);

        var transaction = new HmiFilesTransaction();
        Written.Clear();
        try
        {
            transaction.Write(plan);
            foreach (var (staged, url) in copies)
                transaction.CopyNew(staged, HmiPaths.FullPath(projectDirectory, url), url);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var left = transaction.RollBack();
            throw new InvalidOperationException($"the move failed ({ex.Message}); " +
                                                (left.Count == 0 ? "everything was put back." : $"these could not be put back: {string.Join(", ", left)}."));
        }
        var originals = moves.Select(m => HmiPaths.FullPath(projectDirectory, m.Old)).Where(File.Exists).ToList();
        var problem = Remove(originals);
        if (problem is not null && originals.All(File.Exists))
        {
            var left = transaction.RollBack();
            throw new InvalidOperationException($"the originals could not be removed ({problem}); the copies and registry changes were undone" +
                                                (left.Count == 0 ? "." : $", except {string.Join(", ", left)}."));
        }
        Report(transaction);
        return Task.FromResult(new HmiIdeMoveOutcome(true, false, NewFolders(transaction, projectDirectory), config?.StartupView,
            problem is null ? null : $"Files mode: {problem}; the original may still be on disk."));
    }

    public Task<IReadOnlyList<string>> InTreeAsync(string projectDirectory, IReadOnlyList<string> includes, CancellationToken ct)
    {
        var project = HmiProjectFileText.Parse(HmiFileText.Read(HmiprojPath(projectDirectory)).Text);
        IReadOnlyList<string> listed = includes.Where(i => project.Find(i) is not null || project.HasFolder(i)).ToList();
        return Task.FromResult(listed);
    }

    public Task<string?> ResyncAsync(string projectDirectory, CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<bool> SaveAsync(string hmiprojPath, CancellationToken ct) => Task.FromResult(true);

    public Task<bool> CloseTabAsync(string fullPath, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Recycles the paths (or deletes them permanently where the drive has no Recycle Bin); null or why not.</summary>
    private string? Remove(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return null;
        var permanent = paths.Where(p => !HmiRecycleBin.HasRecycleBin(p)).ToList();
        DeletedPermanently.AddRange(permanent);
        return Recycle(paths);
    }

    private void Report(HmiFilesTransaction transaction)
    {
        foreach (var (url, before, after, diff) in transaction.Written)
            Written.Add(new HmiFileChange(url, "files-updated", before, after, diff));
    }

    private static List<string> NewFolders(HmiFilesTransaction transaction, string projectDirectory)
        => transaction.CreatedDirectories.Select(d => HmiPaths.RelativeUrl(projectDirectory, d)).ToList();

    private static string Stem(string url)
    {
        foreach (var extension in new[] { ".usercontrol", ".content", ".view", ".ts", ".js", ".html", ".css" })
            if (url.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return url[..^extension.Length];
        return url[..^Path.GetExtension(url).Length];
    }
}
