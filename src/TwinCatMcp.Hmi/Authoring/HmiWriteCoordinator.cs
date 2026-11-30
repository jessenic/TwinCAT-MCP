using System.Collections.Concurrent;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>How the HMI project is open, which decides how it may be written.</summary>
public enum HmiWriteMode
{
    /// <summary>Open in the attached XAE: registries through IDE calls, page files through the disk protocol.</summary>
    Ide,

    /// <summary>Open in another XAE: writes are refused (attach to that XAE first).</summary>
    IdeElsewhere,

    /// <summary>No IDE has it: files are the only truth.</summary>
    Files,

    /// <summary>
    /// Open in the attached XAE and also in another one: a disk write would raise the other XAE's blocking reload
    /// prompt (and could cost its unsaved designer work), which no watchdog sees. Writes are refused.
    /// </summary>
    IdeShared,
}

/// <summary>The project a write goes to.</summary>
/// <param name="OwnerXaeProcessId">For <see cref="HmiWriteMode.IdeElsewhere"/> and <see cref="HmiWriteMode.IdeShared"/>: the other XAE that has the project open.</param>
public sealed record HmiWriteTarget(string ProjectName, string ProjectDirectory, HmiWriteMode Mode, int? OwnerXaeProcessId = null);

/// <summary>A designer tab that was closed before a write.</summary>
/// <param name="WasDirty">The tab had unsaved changes, which were saved before it closed.</param>
public sealed record HmiTabState(bool WasDirty, string Message);

/// <summary>
/// The editor side of a write mechanism: closes a file's designer tab before the file changes on disk and reopens it
/// afterwards. In Ide mode this is the attached XAE; a future Files mode has no tabs and plugs in a host whose close
/// returns null.
/// </summary>
public interface IHmiEditorHost
{
    /// <summary>
    /// Saves the file's tab if it has unsaved changes, then closes it. Null when the file is not open. Must not
    /// answer or close any IDE dialog; a blocked IDE is reported by throwing.
    /// </summary>
    Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct);

    /// <summary>Opens the file in its designer again (after a write closed it).</summary>
    Task ReopenAsync(string fullPath, CancellationToken ct);
}

/// <summary>One file a mutating tool touched (or would touch, in a dry run).</summary>
/// <param name="Action">"modified", "created", "unchanged".</param>
public sealed record HmiFileChange(string Path, string Action, string? Sha256Before, string? Sha256After, string? Diff);

/// <summary>The new text for a file, computed from its current text, plus what the agent should know about it.</summary>
public sealed record HmiTransform(string NewText, IReadOnlyList<string> Warnings, IReadOnlyList<string>? Changes = null);

/// <summary>The outcome of <see cref="HmiWriteCoordinator.WriteFileAsync"/>.</summary>
/// <param name="Applied">The file on disk now has the new text.</param>
/// <param name="Conflict">
/// The file is not the version the caller expected: either it changed since the caller read it (expectedHash), or
/// closing its designer tab saved unsaved designer edits. Nothing was written; <see cref="CurrentHash"/> is the hash
/// now on disk: read the file again and redo the edit on top of it.
/// </param>
/// <param name="ReopenFailure">The write is done but reopening the tab failed (e.g. a dialog blocked XAE).</param>
public sealed record HmiFileWriteResult(
    bool Applied,
    bool DryRun,
    HmiFileChange? File,
    bool Conflict,
    string? CurrentHash,
    string? Reason,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Notes,
    Exception? ReopenFailure = null);

/// <summary>Options of one write.</summary>
/// <param name="Reopen">Reopen a designer tab the write had to close.</param>
public sealed record HmiWriteOptions(bool DryRun, bool Reopen = true);

/// <summary>
/// Decides whether and how an HMI project may be written, and runs the page and script write protocol:
/// <list type="number">
/// <item>one writer per project at a time (a per-project lock);</item>
/// <item>read the file and its SHA-256; a hash other than <c>expectedHash</c> is a conflict;</item>
/// <item>apply the transform to that text once, so an invalid edit is refused before the IDE is touched;</item>
/// <item>with an editor host: save and close the file's designer tab (and, for a dependent JSON, its owner's), then
/// <b>read and hash again</b>; if saving the designer changed the file it is a conflict (the designer's text stays on
/// disk, nothing is overwritten);</item>
/// <item>apply the transform to that fresh text and validate (the transform throws <see cref="HmiEditException"/>);</item>
/// <item>write atomically: a temp file in the same folder, then a rename over the original, keeping the encoding,
/// byte order mark and line endings of the file;</item>
/// <item>read back and compare the hash;</item>
/// <item>reopen the tab when it was open;</item>
/// <item>audit.</item>
/// </list>
/// Which modes may write is pluggable: a mode is writable when a host is registered for it.
/// </summary>
public sealed class HmiWriteCoordinator
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyDictionary<HmiWriteMode, IHmiEditorHost> _hosts;
    private readonly Action<string, string> _audit;

    /// <param name="hosts">The editor host of each mode that may write (Ide: the attached XAE; Files: no tabs).</param>
    /// <param name="audit">Called after each write with ("EditSource", "hmi:&lt;url&gt;").</param>
    public HmiWriteCoordinator(IReadOnlyDictionary<HmiWriteMode, IHmiEditorHost> hosts, Action<string, string> audit)
    {
        _hosts = hosts;
        _audit = audit;
    }

    /// <summary>Why <paramref name="target"/> cannot be written in its mode, or null when it can.</summary>
    public string? Refusal(HmiWriteTarget target)
    {
        if (_hosts.ContainsKey(target.Mode))
            return null;
        return target.Mode switch
        {
            HmiWriteMode.IdeElsewhere =>
                $"{target.ProjectName} is open in another XAE{(target.OwnerXaeProcessId is { } pid ? $" (process {pid})" : "")}. Edits must go through that XAE: " +
                "attach_xae_shell to it (list_xae_shell_instances shows its instanceId), then retry. Reading and previews work as they are.",
            HmiWriteMode.Files =>
                $"No XAE has {target.ProjectName} open. Attach to an XAE that has the solution open (attach_xae_shell), or open it with " +
                "open_xae_project (that starts an engineering server that connects to the PLC, so ask the user first), or write it without an " +
                "IDE with ideMode:'files' (Files mode; ask the user first for a real project, or work on a scratch copy: start_hmi_scratch_server).",
            HmiWriteMode.IdeShared =>
                $"{target.ProjectName} is also open in another XAE{(target.OwnerXaeProcessId is { } other ? $" (process {other})" : "")}. Writing its files would raise " +
                "that XAE's reload prompt, and answering it could discard unsaved designer work there. Ask the user to close the project in one of the two XAEs " +
                "(or attach_xae_shell to the XAE they work in and close the other), then retry. Reading and previews work as they are.",
            _ => $"{target.ProjectName} cannot be written in {target.Mode} mode.",
        };
    }

    /// <summary>The editor host for the target's mode; throws with <see cref="Refusal"/> when there is none.</summary>
    public IHmiEditorHost HostFor(HmiWriteTarget target)
        => _hosts.TryGetValue(target.Mode, out var host) ? host : throw new InvalidOperationException(Refusal(target));

    /// <summary>Takes the project's write lock; dispose to release.</summary>
    public static async Task<IDisposable> LockAsync(string projectDirectory, CancellationToken ct)
    {
        // One lock per folder, whatever the spelling (junction, subst drive, UNC share, short name).
        var key = Project.HmiPathIdentity.Normalize(projectDirectory);
        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                gate.Release();
        }
    }

    /// <summary>The page or script write protocol (see the class summary), taking the project lock.</summary>
    public async Task<HmiFileWriteResult> WriteFileAsync(HmiWriteTarget target, HmiProjectPath path, string? expectedHash,
        Func<string, HmiTransform> transform, HmiWriteOptions options, CancellationToken ct)
    {
        using var _ = await LockAsync(target.ProjectDirectory, ct);
        return await WriteFileLockedAsync(target, path, expectedHash, transform, options, ct);
    }

    /// <summary>As <see cref="WriteFileAsync"/> for a caller that already holds <see cref="LockAsync"/>.</summary>
    public async Task<HmiFileWriteResult> WriteFileLockedAsync(HmiWriteTarget target, HmiProjectPath path, string? expectedHash,
        Func<string, HmiTransform> transform, HmiWriteOptions options, CancellationToken ct)
    {
        if (Refusal(target) is { } refusal)
            throw new InvalidOperationException(refusal);
        if (HmiPathPolicy.WriteRefusal(path.Url, target.Mode == HmiWriteMode.Ide) is { } forbidden)
            throw new InvalidOperationException(forbidden);
        if (!File.Exists(path.FullPath))
            throw new FileNotFoundException($"'{path.Url}' does not exist in {target.ProjectName}. New pages are made with create_hmi_item.", path.FullPath);

        var notes = new List<string>();
        var before = HmiFileText.Read(path.FullPath);
        if (expectedHash is not null && !string.Equals(expectedHash.Trim(), before.Sha256, StringComparison.OrdinalIgnoreCase))
            return Conflict(before.Sha256, options.DryRun,
                $"'{path.Url}' changed since it was read (expected {Short(expectedHash)}, now {Short(before.Sha256)}). Read it again and redo the edit on the current text.", notes);

        if (options.DryRun)
        {
            var planned = transform(before.Text);
            var diff = HmiUnifiedDiff.Create(before.Text, planned.NewText, path.Url);
            var after = planned.NewText == before.Text ? before.Sha256 : HmiFileText.Hash(before.Encode(planned.NewText));
            notes.Add("Dry run: nothing was written. When the file is open in the XAE designer with unsaved changes, the real run saves them first and then reports a conflict instead of writing.");
            return new HmiFileWriteResult(false, true,
                new HmiFileChange(path.Url, planned.NewText == before.Text ? "unchanged" : "modified", before.Sha256, after, diff),
                false, null, null, planned.Warnings, planned.Changes ?? [], notes);
        }

        // Plan on the text as it is now, before touching the IDE: an edit its own ops or validation refuse, or text
        // the file cannot store, never saves, closes or reopens the user's designer tab.
        var preview = transform(before.Text);
        if (preview.NewText == before.Text)
            return new HmiFileWriteResult(false, false, new HmiFileChange(path.Url, "unchanged", before.Sha256, before.Sha256, ""), false, null,
                "The edit leaves the file as it is; nothing was written.", preview.Warnings, preview.Changes ?? [], notes);
        _ = before.Encode(preview.NewText);

        var host = _hosts[target.Mode];
        // The designer tabs that write this file: its own and, for a user control's or function's JSON, the owner's.
        var tabs = new List<string>();
        try
        {
            foreach (var file in EditorsOf(path))
            {
                // Not cancellable once started: a close that saves a dirty tab must finish and be accounted for.
                var tab = await host.CloseIfOpenAsync(file, CancellationToken.None);
                if (tab is null)
                    continue;
                tabs.Add(file);
                notes.Add(tab.Message);
            }
            ct.ThrowIfCancellationRequested();

            // The designer may have saved unsaved edits while closing: never write over them.
            var fresh = HmiFileText.Read(path.FullPath);
            if (fresh.Sha256 != before.Sha256)
                return Conflict(fresh.Sha256, false,
                    $"Closing '{path.Url}' in the XAE designer saved changes that were not on disk yet (now {Short(fresh.Sha256)}). Nothing was written: " +
                    "read the page again and redo the edit on top of the designer's version.", notes);

            var planned = transform(fresh.Text);
            if (planned.NewText == fresh.Text)
                return new HmiFileWriteResult(false, false, new HmiFileChange(path.Url, "unchanged", fresh.Sha256, fresh.Sha256, ""), false, null,
                    "The edit leaves the file as it is; nothing was written.", planned.Warnings, planned.Changes ?? [], notes);

            var bytes = fresh.Encode(planned.NewText);
            ct.ThrowIfCancellationRequested();
            WriteAtomically(path.FullPath, bytes);
            // From here on the write has happened: it is reported, never turned into a cancellation.
            var readBack = HmiFileText.Read(path.FullPath);
            var expected = HmiFileText.Hash(bytes);
            if (readBack.Sha256 != expected)
                notes.Add($"Read-back hash {Short(readBack.Sha256)} differs from the written {Short(expected)}: something else changed the file right after the write.");
            if (path.Class == HmiFileClass.Page)
            {
                try { Markup.HmiMarkupDocument.Parse(readBack.Text); }
                catch (InvalidDataException ex) { notes.Add($"The written page does not parse: {ex.Message}"); }
            }
            _audit("EditSource", "hmi:" + path.Url);

            var change = new HmiFileChange(path.Url, "modified", fresh.Sha256, readBack.Sha256, HmiUnifiedDiff.Create(fresh.Text, planned.NewText, path.Url));
            Exception? reopenFailure = null;
            if (options.Reopen)
                foreach (var file in tabs)
                    reopenFailure ??= await TryReopenAsync(host, file, notes);
            tabs.Clear(); // reopened (or deliberately left closed): nothing left for the finally block
            return new HmiFileWriteResult(true, false, change, false, null, null, planned.Warnings, planned.Changes ?? [], notes, reopenFailure);
        }
        finally
        {
            // Refused, cancelled or failed before writing: give the user their tabs back as they were.
            if (options.Reopen)
                foreach (var file in tabs)
                    await TryReopenAsync(host, file, notes);
        }
    }

    /// <summary>
    /// The files whose designer tab writes <paramref name="path"/>: the file itself and, for a dependent JSON, its
    /// owner (Controls/Motor.usercontrol for Controls/Motor.usercontrol.json; the script of a .function.json).
    /// Owners first, so a dirty owner is saved before the JSON is hashed again.
    /// </summary>
    internal static IReadOnlyList<string> EditorsOf(HmiProjectPath path)
    {
        if (path.Class != HmiFileClass.DependentJson)
            return [path.FullPath];
        var owners = new List<string>();
        var withoutJson = path.FullPath[..^".json".Length];
        if (withoutJson.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            owners.Add(withoutJson);
        else if (withoutJson.EndsWith(".function", StringComparison.OrdinalIgnoreCase))
        {
            var stem = withoutJson[..^".function".Length];
            owners.AddRange(new[] { stem + ".js", stem + ".ts" }.Where(File.Exists));
        }
        return [.. owners.Where(File.Exists), path.FullPath];
    }

    /// <summary>Reopens a tab the write closed. Not cancellable: the write it follows is already done or undone.</summary>
    private static async Task<Exception?> TryReopenAsync(IHmiEditorHost host, string fullPath, List<string> notes)
    {
        var name = Path.GetFileName(fullPath);
        try
        {
            await host.ReopenAsync(fullPath, CancellationToken.None);
            notes.Add($"Reopened '{name}' in the designer.");
            return null;
        }
        catch (Exception ex)
        {
            notes.Add($"Could not reopen '{name}' in the designer: {ex.Message}");
            return ex;
        }
    }

    /// <summary>Writes through a temp file in the same folder and a rename, so the file is never half written.</summary>
    public static void WriteAtomically(string fullPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                stream.Write(bytes);
            File.Move(temp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static HmiFileWriteResult Conflict(string currentHash, bool dryRun, string reason, List<string> notes)
        => new(false, dryRun, null, true, currentHash, reason, [], [], notes);

    private static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;
}
