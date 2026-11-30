using System.Text.Json;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scratch;
using TwinCatMcp.Safety;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// Files mode of the authoring tools (Phase 6): writes a project no IDE has open, for CI, scratch copies and
/// machines without XAE. Entered only on request (<c>ideMode:'files'</c>, or a <c>scratch:&lt;id&gt;</c> project) and
/// refused while an IDE or engineering server holds the project. Page files go through the same write protocol as Ide
/// mode (with an editor host that has no tabs); new items and settings are written into the .hmiproj and
/// tchmiconfig.json by span edits that reproduce what TE2000 writes (<see cref="HmiFilesRegistry"/>).
/// </summary>
public static partial class HmiAuthoringTools
{
    internal const string IdeModeDescription =
        "'files' writes the project without an IDE (Files mode: for CI, scratch copies and machines without XAE): allowed only when no XAE " +
        "and no engineering server has the project open; the .hmiproj and tchmiconfig.json are then edited the way TE2000 writes them. " +
        "Omit to write through the attached XAE (Ide mode). A 'scratch:<id>' project always uses Files mode. Ask the user before using " +
        "'files' on a real project (not a scratch copy).";

    /// <summary>Whether a call writes in Files mode, or why it may not.</summary>
    internal readonly record struct FilesDecision(bool Use, string? Refusal);

    internal static FilesDecision FilesMode(HmiTools.HmiContext context, string? ideMode)
    {
        var scratch = new HmiScratchStore().FindByProjectDirectory(context.Project.Directory);
        var requested = HmiFilesModeGuard.Requested(ideMode);
        // A scratch copy is written in Files mode unless an XAE has it open (then it is edited in that XAE like any project).
        if (!requested && (scratch is null || context.Mode != HmiTools.HmiMode.Files))
            return new FilesDecision(false, null);
        switch (context.Mode)
        {
            case HmiTools.HmiMode.Ide:
                return new FilesDecision(false, $"ideMode 'files' is refused: {context.Project.Name} is open in the attached XAE, which owns its registries. " +
                                                "Omit ideMode to edit it in Ide mode.");
            case HmiTools.HmiMode.IdeElsewhere:
                return new FilesDecision(false, $"ideMode 'files' is refused: {context.Project.Name} is open in another XAE (process {context.Server?.ParentProcessId}). " +
                                                "Attach to it (attach_xae_shell) and edit in Ide mode, or ask the user to close it there.");
        }
        var servers = HmiEngineeringServerLocator.Find(context.Project.Directory);
        var own = scratch?.ServerProcessId is { } pid && scratch.OwnerProcessId == Environment.ProcessId ? pid : (int?)null;
        if (HmiFilesModeGuard.Refusal(context.Project.Name, servers, own) is { } refusal)
            return new FilesDecision(false, refusal);
        // No engineering server does not mean no IDE: its server may have crashed, be restarting or the project still
        // be loading. An IDE with the solution open would raise its reload prompt and save its registries over ours.
        return HeldByIde(context.Project.Name, scratch?.SolutionPath, context.Project.Directory) is { } held
            ? new FilesDecision(false, held)
            : new FilesDecision(true, null);
    }

    /// <summary>The IDE processes that have the project's solution open (<see cref="HmiXaeHolders.Find"/>; replaceable in tests).</summary>
    internal static Func<string?, string, IReadOnlyList<HmiXaeHolder>> FindIdeHolders { get; set; } = HmiXaeHolders.Find;

    /// <summary>Why Files mode may not write the project because an IDE process has its solution open, or null.</summary>
    internal static string? HeldByIde(string projectName, string? solutionPath, string projectDirectory)
    {
        var holders = FindIdeHolders(solutionPath, projectDirectory);
        return holders.Count == 0
            ? null
            : $"{projectName} is open in {HmiXaeHolders.Describe(holders)} although no engineering server serves it right now (it may be loading, " +
              "restarting or have crashed). Files mode never writes a project an IDE has open: the IDE would raise its reload prompt and save its own " +
              "registries over the change. Attach to that XAE (attach_xae_shell) and edit in Ide mode, or ask the user to close the solution there first.";
    }

    private static HmiNewItemKind FilesKind(XaeShellSession.HmiNewItemKind kind) => kind switch
    {
        XaeShellSession.HmiNewItemKind.View => HmiNewItemKind.View,
        XaeShellSession.HmiNewItemKind.Content => HmiNewItemKind.Content,
        _ => HmiNewItemKind.UserControl,
    };

    /// <summary>create_hmi_item in Files mode: TE2000's template, the ops, and the registries as the IDE writes them.</summary>
    private static async Task<string> CreateInFilesModeAsync(Result result, HmiTools.HmiContext context, SafetyGate safety,
        XaeShellSession.HmiNewItemKind itemKind, string extension, string trimmed, int? width, int? height, JsonElement[]? ops,
        string? copyFrom, bool strict, bool dryRun, CancellationToken ct)
    {
        var directory = context.Project.Directory;
        var page = HmiPathPolicy.Resolve(directory, trimmed + extension);
        if (HmiPathPolicy.WriteRefusal(page.Url, ideMode: false) is { } forbidden)
            return result.Refuse(forbidden);
        var name = Path.GetFileName(trimmed);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_\\-]*$"))
            return result.Refuse($"'{name}' is not a usable page name: it becomes the root control's id, so use letters, digits, '_' and '-', starting with a letter.");
        var kind = FilesKind(itemKind);
        var dependent = kind == HmiNewItemKind.UserControl ? HmiPathPolicy.Resolve(directory, page.Url + ".json") : null;
        var targets = dependent is null ? new[] { page } : [page, dependent];
        var existing = targets.Where(t => File.Exists(t.FullPath) || Directory.Exists(t.FullPath)).Select(t => t.Url).ToList();
        if (existing.Count > 0)
            return result.Refuse($"{string.Join(", ", existing)} already exists; create_hmi_item never overwrites (edit the page with edit_hmi_page, or choose another path).");

        HmiProjectFileText projectFile;
        try { projectFile = HmiProjectFileText.Parse(HmiFileText.Read(context.Project.HmiprojPath).Text); }
        catch (FormatException ex) { return result.Refuse($"The .hmiproj cannot be edited in Files mode: {ex.Message}"); }
        if (targets.FirstOrDefault(t => projectFile.Find(t.Include) is not null) is { } listed)
            return result.Refuse($"The .hmiproj already lists '{listed.Include}' (the file is not on disk): remove that stale item first.");

        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var rootId = name;
        if (kind != HmiNewItemKind.UserControl)
        {
            // Views and contents share one id space: TE2000 gives the new root "<name>_1" (then _2 …) when a control of
            // another view or content already has the id (verified: a second "P6Content" got "P6Content_1").
            var ids = workspace.Pages.Where(p => !p.Key.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.Value.Nodes.Select(n => n.Id).OfType<string>()).ToHashSet(StringComparer.Ordinal);
            rootId = HmiFilesRegistry.UniqueRootId(name, ids);
            if (rootId != name)
                result.Notes.Add($"Another view or content already uses the id '{name}', so the new root control is '{rootId}' (as TE2000 names it).");
        }
        string? sourceText = null;
        if (copyFrom is not null)
            sourceText = (workspace.FindPage(copyFrom) ?? throw new ArgumentException($"copyFrom: no page '{copyFrom}' in {workspace.Project.Name}.")).Text;

        string pageText;
        try
        {
            pageText = BuildNewPage(workspace, page.Url, itemKind, HmiItemTemplates.Page(kind, rootId), width, height, sourceText, copyFrom, ops, strict,
                out var warnings, out var changes);
            result.Warnings.AddRange(warnings);
            result.Changes.AddRange(changes);
        }
        catch (HmiEditException ex) { return result.Refuse(ex.Message); }

        string? dependentText = null;
        if (dependent is not null)
        {
            var packages = HmiPackages.Read(directory);
            if (packages.Find(HmiPackages.FrameworkId) is not { } framework || packages.PackagesFolder is null)
                return result.Refuse($"packages.config pins no {HmiPackages.FrameworkId}, so the user control's $schema path cannot be written; open the project in XAE once.");
            var frameworkDirectory = framework.Directory ?? Path.Combine(packages.PackagesFolder, $"{framework.Id}.{framework.Version}");
            dependentText = HmiItemTemplates.UserControlConfig(dependent.FullPath, Path.Combine(frameworkDirectory, "runtimes", HmiPackages.RuntimeFolder));
        }

        IReadOnlyList<HmiPlannedFile> Plan()
        {
            var planned = new List<HmiPlannedFile> { new(page.Url, page.FullPath, null, pageText) };
            if (dependent is not null)
                planned.Add(new HmiPlannedFile(dependent.Url, dependent.FullPath, null, dependentText!));
            planned.AddRange(HmiFilesRegistry.PlanCreate(directory, context.Project.HmiprojPath, kind, page.Url));
            return planned;
        }

        IReadOnlyList<HmiPlannedFile> plan;
        try { plan = Plan(); }
        catch (FormatException ex) { return result.Refuse($"The registries cannot be edited in Files mode: {ex.Message}"); }
        var registryKey = HmiFilesRegistry.RegistryKey(kind);
        if (dryRun)
        {
            result.DryRun = true;
            foreach (var file in plan.Where(f => f.Changes))
                result.Files.Add(new HmiFileChange(file.Url, file.IsNew ? "create" : "modify", file.Original?.Sha256, null, HmiUnifiedDiff.Create(file.Before ?? "", file.NewText, file.Url)));
            result.Registry = new { Hmiproj = "Content item added (Files mode)", Tchmiconfig = $"{registryKey} entry added (Files mode)" };
            result.Notes.Add("Dry run: nothing was written. Files mode writes exactly these texts.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiCreateItem", $"{context.Project.Name}/{page.Url} (Files mode)");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using (await HmiWriteCoordinator.LockAsync(directory, ct))
        {
            // Plan again under the lock: the registries are written from their text as it is now.
            try { plan = Plan(); }
            catch (FormatException ex) { return result.Refuse($"The registries cannot be edited in Files mode: {ex.Message}"); }
            if (targets.Any(t => File.Exists(t.FullPath)))
                return result.Refuse($"'{page.Url}' appeared while the item was planned; nothing was written.");
            // What this call wrote, so a failure part-way can put every file back (a half-registered item could not be
            // created again: the page exists and the .hmiproj lists it).
            var written = new List<(HmiPlannedFile File, byte[]? Previous, string WrittenHash)>();
            var createdDirectories = new List<string>();
            try
            {
                foreach (var file in plan.Where(f => f.Changes))
                {
                    var bytes = file.Encode();
                    byte[]? previous = null;
                    if (file.IsNew)
                    {
                        CreateDirectories(Path.GetDirectoryName(file.FullPath)!, createdDirectories);
                        using var stream = new FileStream(file.FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        stream.Write(bytes);
                    }
                    else
                    {
                        previous = File.ReadAllBytes(file.FullPath);
                        if (HmiFileText.Hash(previous) != file.Original!.Sha256)
                            throw new IOException($"'{file.Url}' changed while it was written.");
                        HmiWriteCoordinator.WriteAtomically(file.FullPath, bytes);
                    }
                    var after = HmiFileText.Hash(bytes);
                    written.Add((file, previous, after));
                    result.MayHaveApplied = true;
                    safety.CheckSourceEdit("hmi:" + file.Url);
                    result.Files.Add(new HmiFileChange(file.Url, file.IsNew ? "created" : "modified", file.Original?.Sha256, after,
                        file.IsNew ? null : HmiUnifiedDiff.Create(file.Before!, file.NewText, file.Url)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HmiEditException)
            {
                var notRestored = RollBack(written, createdDirectories);
                result.Applied = false;
                result.Files.Clear();
                if (notRestored.Count == 0)
                {
                    result.MayHaveApplied = null;
                    result.Reason = $"create_hmi_item (Files mode) stopped while writing: {ex.Message} Every file this call had written was put back; nothing changed. Retry.";
                }
                else
                {
                    result.MayHaveApplied = true;
                    result.Reason = $"create_hmi_item (Files mode) stopped while writing: {ex.Message} These files could not be put back (something else changed them, " +
                                    $"or they are locked): {string.Join(", ", notRestored)}. Check them with list_hmi_items and validate_hmi_project.";
                }
                return result.Serialize();
            }
        }

        var model = HmiProject.Load(context.Project.HmiprojPath);
        var listedInProject = model.Items.Any(i => string.Equals(i.Url, page.Url, StringComparison.OrdinalIgnoreCase));
        var list = kind switch
        {
            HmiNewItemKind.View => model.Config?.Views,
            HmiNewItemKind.Content => model.Config?.Content,
            _ => model.Config?.UserControls,
        } ?? [];
        var listedInConfig = list.Any(u => string.Equals(HmiPaths.ToUrl(u), page.Url, StringComparison.OrdinalIgnoreCase));
        var origin = HmiPreviewTools.Origin(context);
        result.Registry = new
        {
            Hmiproj = listedInProject ? "listed" : "MISSING",
            Tchmiconfig = listedInConfig ? $"listed in {registryKey}" : $"MISSING from {registryKey}",
            Http = origin is null ? null : await HttpStatusAsync(origin, page.Url, ct),
        };
        result.Applied = true;
        result.MayHaveApplied = null;
        result.Sha256 = HmiFileText.Read(page.FullPath).Sha256;
        result.Notes.Add("Files mode: tchmi.project.Schema.json is not written; TE2000 regenerates it when it next loads the project.");
        if (origin is not null)
            result.Notes.Add("Preview it with screenshot_hmi_page (a scratch server shows the runtime look by default).");
        return result.Serialize();
    }

    private static void CreateDirectories(string directory, List<string> created)
    {
        var missing = new Stack<string>();
        for (var d = directory; !string.IsNullOrEmpty(d) && !Directory.Exists(d); d = Path.GetDirectoryName(d))
            missing.Push(d);
        while (missing.Count > 0)
        {
            var d = missing.Pop();
            Directory.CreateDirectory(d);
            created.Add(d);
        }
    }

    /// <summary>
    /// Undoes a part-way Files-mode create in reverse order: a created file is deleted and a modified file gets its
    /// previous bytes back, each only while it still has the hash this call wrote (never over someone else's change);
    /// folders this call created are removed when empty. Returns the URLs that could not be put back.
    /// </summary>
    internal static List<string> RollBack(List<(HmiPlannedFile File, byte[]? Previous, string WrittenHash)> written, List<string> createdDirectories)
    {
        var failed = new List<string>();
        for (var i = written.Count - 1; i >= 0; i--)
        {
            var (file, previous, writtenHash) = written[i];
            try
            {
                if (!File.Exists(file.FullPath) || HmiFileText.Hash(File.ReadAllBytes(file.FullPath)) != writtenHash)
                {
                    failed.Add(file.Url);
                    continue;
                }
                if (previous is null)
                    File.Delete(file.FullPath);
                else
                    HmiWriteCoordinator.WriteAtomically(file.FullPath, previous);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(file.Url);
            }
        }
        for (var i = createdDirectories.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(createdDirectories[i]) && !Directory.EnumerateFileSystemEntries(createdDirectories[i]).Any())
                    Directory.Delete(createdDirectories[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return failed;
    }

    /// <summary>set_hmi_project_config in Files mode: the values written into tchmiconfig.json as the IDE writes them.</summary>
    private static async Task<string> SetConfigInFilesModeAsync(Result result, HmiTools.HmiContext context, SafetyGate safety,
        Dictionary<string, string?> requested, bool dryRun, CancellationToken ct)
    {
        if (requested.ContainsKey("locale"))
            return result.Refuse("locale cannot be set in Files mode: TE2000 keeps the active locale outside tchmiconfig.json. Set it in Ide mode.");
        var path = Path.Combine(context.Project.Directory, "Properties", "tchmiconfig.json");
        var values = requested.ToDictionary(p => p.Key, p => p.Value!);
        string Plan(string text) => HmiFilesRegistry.SetConfigValues(text, values);
        var before = HmiFileText.Read(path);
        string planned;
        try { planned = Plan(before.Text); }
        catch (FormatException ex) { return result.Refuse($"tchmiconfig.json cannot be edited in Files mode: {ex.Message}"); }
        var diff = HmiUnifiedDiff.Create(before.Text, planned, HmiFilesRegistry.TchmiconfigUrl);
        if (dryRun)
        {
            result.DryRun = true;
            result.Files.Add(new HmiFileChange(HmiFilesRegistry.TchmiconfigUrl, planned == before.Text ? "unchanged" : "modify", before.Sha256, null, diff));
            result.Notes.Add("Dry run: nothing was written.");
            return result.Serialize();
        }
        var audit = safety.CheckAutomationOperation("HmiConfig", $"{context.Project.Name}: {string.Join(", ", values.Select(p => $"{p.Key}={p.Value}"))} (Files mode)");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);
        using (await HmiWriteCoordinator.LockAsync(context.Project.Directory, ct))
        {
            var fresh = HmiFileText.Read(path);
            if (fresh.Sha256 != before.Sha256)
            {
                result.Conflict = true;
                result.CurrentHash = fresh.Sha256;
                return result.Refuse("tchmiconfig.json changed while the change was planned; nothing was written. Retry.");
            }
            if (planned == fresh.Text)
            {
                result.Notes.Add("tchmiconfig.json already has these values; nothing was written.");
                result.Applied = true;
                return result.Serialize();
            }
            var bytes = fresh.Encode(planned);
            HmiWriteCoordinator.WriteAtomically(path, bytes);
            safety.CheckSourceEdit("hmi:" + HmiFilesRegistry.TchmiconfigUrl);
            result.Files.Add(new HmiFileChange(HmiFilesRegistry.TchmiconfigUrl, "modified", fresh.Sha256, HmiFileText.Hash(bytes), diff));
        }
        var after = ReadConfigKeys(context.Project.Directory);
        var verified = requested.All(p => string.Equals(after.GetValueOrDefault(p.Key), p.Value, StringComparison.Ordinal));
        result.Applied = true;
        result.Registry = new { Tchmiconfig = requested.ToDictionary(p => p.Key, p => after.GetValueOrDefault(p.Key)), Verified = verified };
        return result.Serialize();
    }
}
