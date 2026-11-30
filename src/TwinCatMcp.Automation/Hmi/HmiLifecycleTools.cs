using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Lifecycle;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Symbols;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Result = TwinCatMcp.Automation.Hmi.HmiAuthoringTools.Result;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// The mechanism that removes, renames and moves project items in one write mode. Ide mode goes through the
/// attached XAE (TE2000's DeleteChild, Name and AddExistingItem_2); Files mode moves, copies and recycles the files
/// and edits the registries itself (<see cref="HmiFilesItemHost"/>).
/// </summary>
internal interface IHmiItemHost
{
    Task<HmiIdeDeleteOutcome> DeleteAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, CancellationToken ct);
    Task<HmiIdeMoveOutcome> RenameAsync(string projectDirectory, string include, string newInclude, HmiConfigChange? config, CancellationToken ct);
    Task<HmiIdeMoveOutcome> MoveAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, string newInclude,
        string stagedFile, IReadOnlyList<string> stagedDependents, HmiConfigChange? config, CancellationToken ct);
    Task<IReadOnlyList<string>> InTreeAsync(string projectDirectory, IReadOnlyList<string> includes, CancellationToken ct);
    Task<string?> ResyncAsync(string projectDirectory, CancellationToken ct);
    Task<bool> SaveAsync(string hmiprojPath, CancellationToken ct);
    Task<bool> CloseTabAsync(string fullPath, CancellationToken ct);
}

/// <summary>The attached XAE as the item host.</summary>
internal sealed class HmiIdeItemHost(XaeShellSession session) : IHmiItemHost
{
    public Task<HmiIdeDeleteOutcome> DeleteAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, CancellationToken ct)
        => session.DeleteHmiItemAsync(projectDirectory, include, dependentIncludes, ct);

    public Task<HmiIdeMoveOutcome> RenameAsync(string projectDirectory, string include, string newInclude, HmiConfigChange? config, CancellationToken ct)
        => session.RenameHmiItemAsync(projectDirectory, include, newInclude, config, ct);

    public Task<HmiIdeMoveOutcome> MoveAsync(string projectDirectory, string include, IReadOnlyList<string> dependentIncludes, string newInclude,
        string stagedFile, IReadOnlyList<string> stagedDependents, HmiConfigChange? config, CancellationToken ct)
        => session.MoveHmiItemAsync(projectDirectory, include, dependentIncludes, newInclude, stagedFile, stagedDependents, config, ct);

    public Task<IReadOnlyList<string>> InTreeAsync(string projectDirectory, IReadOnlyList<string> includes, CancellationToken ct)
        => session.FindHmiItemsAsync(projectDirectory, includes, ct);

    public Task<string?> ResyncAsync(string projectDirectory, CancellationToken ct) => session.ResyncHmiRegistryAsync(projectDirectory, ct);

    public Task<bool> SaveAsync(string hmiprojPath, CancellationToken ct) => session.SaveDteProjectAsync(hmiprojPath, ct);

    public async Task<bool> CloseTabAsync(string fullPath, CancellationToken ct) => await session.CloseHmiDocumentAsync(fullPath, ct) is not null;
}

/// <summary>
/// TwinCAT HMI lifecycle and IDE extras (Phase 5): delete and rename items with their references, build the
/// project, manage its NuGet packages and map PLC symbols into the HMI server. Every tool goes through the attached
/// XAE (Mode Ide); projects open in another XAE or in two XAEs are refused like the authoring tools. delete and rename
/// also work in Files mode (ideMode:'files' or a scratch copy); build, packages and symbol mapping need the IDE
/// (restore_hmi_packages restores without one). Every mutating tool takes dryRun and returns the authoring tools' result shape.
/// Nothing here answers or closes an IDE dialog: a blocked XAE is reported as Blocked.
/// </summary>
[McpServerToolType]
public static class HmiLifecycleTools
{
    private const string ProjectDescription =
        "HMI project: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE.";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>How Files mode removes originals: the Recycle Bin (tests replace it so they do not fill the user's bin).</summary>
    internal static Func<IReadOnlyList<string>, string?> FilesRecycle { get; set; } = HmiRecycleBin.Send;

    /// <summary>The item mechanism per write mode (a new Files host per call: it reports what the call wrote).</summary>
    internal static Func<XaeShellSession, IReadOnlyDictionary<HmiWriteMode, IHmiItemHost>> ItemHosts { get; set; } =
        session => new Dictionary<HmiWriteMode, IHmiItemHost>
        {
            [HmiWriteMode.Ide] = new HmiIdeItemHost(session),
            [HmiWriteMode.Files] = new HmiFilesItemHost { Recycle = FilesRecycle },
        };

    // --- delete_hmi_item ------------------------------------------------------------------------------------

    [McpServerTool(Name = "delete_hmi_item"), Description(
        "Deletes a TwinCAT HMI item (view, content, user control with its .usercontrol.json, function with its .function.json and compiled " +
        ".js, any other file, or a folder) through the attached XAE. TE2000's DeleteChild PERMANENTLY removes the file from storage (no Recycle " +
        "Bin), which is why the tool first copies every file to %LOCALAPPDATA%\\TwinCatMcp\\hmi-trash\\<time>_<project>_delete\\ (returned as " +
        "Registry.Backup). Runs as a dry run by default: it lists the files, the places that still use the item (region/container target content, " +
        "user control hosts, %f% and trigger URLs, function calls, scripts) and the registry entries the IDE drops. Refuses the startup view, the " +
        "login page, server configuration and other never-written paths, and refuses a referenced item unless force=true. ALWAYS show the dry run " +
        "to the user and ask before running it with dryRun=false and confirm=true; ask again before using force. After the delete it forces the " +
        "IDE's registry resync (ChangeStartupView of the current startup view), saves the project and checks that tchmiconfig.json and the .hmiproj " +
        "no longer list the item, else reports STALE_REGISTRY_ENTRY. Needs Mode Ide, or ideMode='files' (Files mode, no IDE; also for " +
        "scratch:<id> projects): the same plan, backup and confirmation, then the files go to the Windows Recycle Bin and their .hmiproj, " +
        "tchmiconfig.json and tsconfig entries are removed as TE2000 removes them, in one transaction.")]
    public static async Task<string> DeleteHmiItem(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Project-relative path of the item or folder, e.g. 'Pages/Motors.content', 'Controls/Motor.usercontrol', 'Functions/FormatSpeed.ts', 'Pages/Old'.")] string path,
        [Description("Must be true to delete (with dryRun=false). Set it only after the user agreed to the dry run's plan.")] bool confirm = false,
        [Description("true (default): show the plan, delete nothing.")] bool dryRun = true,
        [Description("Delete even though other pages still use the item (they will show a missing page, user control or function). Only after asking the user.")] bool force = false,
        [Description(HmiAuthoringTools.IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = HmiAuthoringTools.FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = HmiAuthoringTools.Target(context);
        if (Refusal(session, safety, target, files.Use) is { } refusal)
            return result.Refuse(refusal);
        var host = ItemHosts(session)[target.Mode];
        var directory = context.Project.Directory;

        HmiDeletePlan plan;
        try
        {
            var resolved = HmiPathPolicy.Resolve(directory, path.Trim().TrimEnd('/', '\\'));
            plan = HmiItemLifecycle.PlanDelete(HmiWorkspace.Load(context.Project.HmiprojPath), resolved.Url);
        }
        catch (ArgumentException ex) { return result.Refuse(ex.Message); }
        var item = plan.Item;

        foreach (var file in plan.Files)
        {
            var full = HmiPaths.FullPath(directory, file);
            result.Files.Add(new HmiFileChange(file, "delete", File.Exists(full) ? HmiFileText.Hash(File.ReadAllBytes(full)) : null, null, null));
        }
        if (item.Kind == HmiLifecycleKind.Folder)
            result.Changes.Add($"delete folder {item.Url}/ with {plan.Files.Count} file(s)");
        else
            result.Changes.Add($"delete {item.Kind.ToString().ToLowerInvariant()} {item.Url}" + (plan.Files.Count > 1 ? $" with {string.Join(", ", plan.Files.Skip(1))}" : ""));
        var references = plan.References.Select(Describe).ToList();
        if (plan.Refusals.Count > 0)
        {
            result.Registry = new { References = NullIfEmpty(references) };
            return result.Refuse(string.Join(" ", plan.Refusals));
        }
        if (references.Count > 0 && !force)
        {
            result.Registry = new { References = references, ExpectedRegistryChanges = NullIfEmpty(plan.Registry) };
            return result.Refuse($"'{item.Url}' is still used in {references.Count} place(s) (listed in Registry.References). Remove or change those first " +
                                 "(edit_hmi_page), or, only if the user agrees to leave them broken, pass force=true.");
        }
        if (references.Count > 0)
            result.Warnings.Add($"force=true: {references.Count} place(s) still use '{item.Url}' and will be broken: {string.Join("; ", references.Take(5))}{(references.Count > 5 ? " …" : "")}");

        IReadOnlyList<string> inTree;
        try { inTree = await host.InTreeAsync(directory, [HmiPaths.ToInclude(item.Url)], cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        if (inTree.Count == 0)
            return result.Refuse($"'{item.Url}' is not an item of the {(files.Use ? ".hmiproj" : "XAE project tree")} (only on disk), so {(files.Use ? "Files mode does not delete it" : "TE2000 cannot delete it")}. " +
                                 "It is not part of the project; ask the user whether to delete the file by hand.");

        if (dryRun)
        {
            result.DryRun = true;
            result.Registry = new
            {
                References = NullIfEmpty(references),
                ExpectedRegistryChanges = NullIfEmpty(plan.Registry),
                Backup = $"{HmiTrash.DefaultRoot}\\<time>_{context.Project.Name}_delete\\",
            };
            result.Notes.Add((files.Use
                                 ? "Dry run: nothing was deleted. Files mode moves the files to the Recycle Bin and removes their registry entries; the real run also backs them up first. "
                                 : "Dry run: nothing was deleted. TE2000 deletes the files permanently; the real run backs them up first. ") +
                             "Show this plan to the user; run again with dryRun=false and confirm=true only after they agree.");
            return result.Serialize();
        }
        if (!confirm)
            return result.Refuse("confirm=true is required to delete (with dryRun=false). Show the dry run to the user and ask first: the delete is permanent apart from the backup.");

        var audit = safety.CheckAutomationOperation("HmiDeleteItem", $"{context.Project.Name}/{item.Url}{(force && references.Count > 0 ? " (force)" : "")}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var collector = files.Use ? HmiErrorCollector.None : await HmiErrorCollector.StartAsync(session, cancellationToken);
        var watched = HmiAuthoringTools.WatchedFiles(directory);
        try
        {
            // Editor tabs first, of every file (pages, scripts, stylesheets, themes, localizations …): a dirty tab is saved
            // (its text then goes into the backup) and closed, so XAE keeps no buffer of a file that is about to disappear.
            foreach (var file in plan.Files)
            {
                var full = HmiPaths.FullPath(directory, file);
                if (File.Exists(full) && await host.CloseTabAsync(full, CancellationToken.None))
                    result.Notes.Add($"Closed '{file}' in XAE (unsaved changes there were saved first and are in the backup).");
            }
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }

        HmiTrashEntry backup;
        try { backup = HmiTrash.Backup(directory, context.Project.Name, "delete", plan.Files); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result.Refuse($"The backup failed ({ex.Message}); nothing was deleted.");
        }
        for (var i = 0; i < result.Files.Count; i++)
            if (backup.Files.FirstOrDefault(f => f.Url.Equals(result.Files[i].Path, StringComparison.OrdinalIgnoreCase)) is { } saved)
                result.Files[i] = result.Files[i] with { Sha256Before = saved.Sha256 };

        HmiIdeDeleteOutcome outcome;
        var dependents = item.Kind == HmiLifecycleKind.Folder ? [] : item.Dependents.Select(HmiPaths.ToInclude).ToList();
        try
        {
            result.MayHaveApplied = true;
            outcome = await host.DeleteAsync(directory, HmiPaths.ToInclude(item.Url), dependents, cancellationToken);
        }
        catch (HmiIdeBlockedException blocked) { return Backed(result.Block(blocked, mayHaveApplied: true)); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            result.MayHaveApplied = files.Use ? null : true;
            result.Reason = $"{(files.Use ? "Files mode" : "TE2000")} did not delete '{item.Url}': {ex.Message}";
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
            result.Registry = new { Backup = backup.Folder };
            return result.Serialize();
        }
        if (outcome.LastError is { } lastError)
            result.Warnings.Add("TE2000 reported: " + lastError);

        // Compiler output that is not a project item of its own goes with its script (it is in the backup; in Files
        // mode it goes to the Recycle Bin with the rest).
        if (files.Use)
        {
            var outputs = item.Generated.Select(g => HmiPaths.FullPath(directory, g)).Where(File.Exists).ToList();
            if (outputs.Count > 0 && FilesRecycle(outputs) is { } recycleProblem)
                result.Warnings.Add($"The compiled output could not be moved to the Recycle Bin: {recycleProblem}");
        }
        else
            foreach (var generated in item.Generated)
            {
                var full = HmiPaths.FullPath(directory, generated);
                try
                {
                    if (File.Exists(full))
                        File.Delete(full);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Warnings.Add($"'{generated}' (compiled output) could not be removed: {ex.Message}");
                }
            }
        if (host is HmiFilesItemHost filesHost && filesHost.DeletedPermanently.Count > 0)
            result.Warnings.Add($"{string.Join(", ", filesHost.DeletedPermanently.Select(p => HmiPaths.RelativeUrl(directory, p)))}: the drive has no Recycle Bin, so " +
                                $"{(filesHost.DeletedPermanently.Count == 1 ? "it was" : "they were")} deleted permanently; the backup is in {backup.Folder}.");

        var xaePid = files.Use ? null : await session.GetXaeProcessIdAsync(cancellationToken);
        List<string> onDisk, hmiproj, config;
        try
        {
            await Ide(result, "save the project", async () =>
            {
                if (!await host.SaveAsync(context.Project.HmiprojPath, cancellationToken))
                    result.Warnings.Add("The HMI project was not found among the solution's projects to save; save the project in XAE (save_project).");
            });
            (onDisk, hmiproj, config) = await VerifyGoneAsync(context, plan.Files, item, xaePid, cancellationToken);
            if (hmiproj.Count + config.Count > 0)
            {
                // One more resync and save before calling it stale.
                await Ide(result, "resync the registries", () => host.ResyncAsync(directory, cancellationToken));
                await Ide(result, "save the project", () => host.SaveAsync(context.Project.HmiprojPath, cancellationToken));
                (onDisk, hmiproj, config) = await VerifyGoneAsync(context, plan.Files, item, xaePid, cancellationToken);
            }
        }
        catch (HmiIdeBlockedException blocked) { return Backed(result.Block(blocked, mayHaveApplied: true)); }
        var stale = hmiproj.Count + config.Count > 0;
        result.Registry = new
        {
            Backup = backup.Folder,
            Mechanism = files.Use ? "Files mode: registry entries removed, files moved to the Recycle Bin" : null,
            ResyncedWithStartupView = outcome.StartupView,
            Disk = onDisk.Count == 0 ? "removed" : $"still on disk: {string.Join(", ", onDisk)}",
            Hmiproj = hmiproj.Count == 0 ? "not listed" : $"STALE_REGISTRY_ENTRY: still lists {string.Join(", ", hmiproj)}",
            Tchmiconfig = config.Count == 0 ? "not listed" : $"STALE_REGISTRY_ENTRY: still lists {string.Join(", ", config)}",
            StillInTree = NullIfEmpty(outcome.StillInTree),
        };
        if (stale)
            result.Warnings.Add("STALE_REGISTRY_ENTRY: the IDE still lists the deleted item. Save the project in XAE (save_project) and run validate_hmi_project; " +
                                "reopening the solution makes the IDE rebuild the registries.");
        if (onDisk.Count > 0)
            result.Warnings.Add($"Still on disk after the delete: {string.Join(", ", onDisk)} (files that were not project items stay; they are in the backup too).");
        result.Files.AddRange(host is HmiFilesItemHost written ? written.Written : HmiAuthoringTools.SideEffects(directory, watched));
        result.Applied = !outcome.StillInTree.Any() && onDisk.Count(f => plan.Files.Take(1 + item.Dependents.Count).Contains(f, StringComparer.OrdinalIgnoreCase)) == 0;
        result.MayHaveApplied = result.Applied ? null : true;
        if (!result.Applied)
            result.Reason = "The delete did not complete: see Registry and Warnings.";
        result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();

        string Backed(string json)
        {
            result.Notes.Add($"Backup of the files: {backup.Folder}");
            return result.Serialize();
        }
    }

    /// <summary>Files still on disk, .hmiproj items and tchmiconfig entries that still name the deleted files (waits up to 15 s for the IDE).</summary>
    private static async Task<(List<string> Disk, List<string> Hmiproj, List<string> Config)> VerifyGoneAsync(HmiTools.HmiContext context,
        IReadOnlyList<string> files, HmiItemInfo item, int? xaePid, CancellationToken ct)
    {
        var directory = context.Project.Directory;
        List<string> disk = [], hmiproj = [], config = [];
        var names = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        // A function is registered by its .js URL.
        foreach (var file in files.Where(f => f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)))
            names.Add(file[..^3] + ".js");
        bool Named(string u) => names.Contains(HmiPaths.ToUrl(u).TrimStart('/'))
                                || (item.Kind == HmiLifecycleKind.Folder && HmiPaths.ToUrl(u).TrimStart('/').StartsWith(item.Url + "/", StringComparison.OrdinalIgnoreCase));
        await WaitWatchingAsync(() =>
        {
            disk = files.Where(f => File.Exists(HmiPaths.FullPath(directory, f))).ToList();
            var model = HmiProject.Load(context.Project.HmiprojPath);
            hmiproj = model.Items.Where(i => Named(i.Url)).Select(i => i.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (item.Kind == HmiLifecycleKind.Folder)
                hmiproj.AddRange(model.Folders.Where(f => HmiPaths.ToUrl(f).TrimEnd('/').Equals(item.Url, StringComparison.OrdinalIgnoreCase)).Select(f => HmiPaths.ToUrl(f) + "/"));
            var c = model.Config;
            config = c is null ? [] : c.Views.Concat(c.Content).Concat(c.UserControls).Concat(c.UserFunctions).Concat(c.DependencyFiles.Select(d => d.Name))
                .Where(Named).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return hmiproj.Count == 0 && config.Count == 0 && disk.Count == 0;
        }, TimeSpan.FromSeconds(15), xaePid, ct);
        return (disk, hmiproj, config);
    }

    // --- rename_hmi_item ------------------------------------------------------------------------------------

    [McpServerTool(Name = "rename_hmi_item"), Description(
        "Renames or moves a TwinCAT HMI view, content, user control (with its .usercontrol.json), function (with its .function.json and " +
        "compiled .js), HTML page or image through the attached XAE and rewrites the places that name it: region and container target " +
        "content, user control hosts, URLs in trigger and script-block JSON and JavaScript actions, string literals in %f% expressions; for a " +
        "function, which takes the new file name as its name, its description, its code and every %f% call and Function action. The startup " +
        "view and login page move with the item (ChangeStartupView/ChangeLoginPage while the original still exists). A view, content, user " +
        "control or file in its own folder is renamed by the IDE (ITcHmiItem.Name); a move to another folder and a function rename stage " +
        "copies, add them with AddExistingItem_2 and remove the original with DeleteChild (backed up first to " +
        "%LOCALAPPDATA%\\TwinCatMcp\\hmi-trash). The new path must be free on disk and in the project tree (never overwrites). References " +
        "are rewritten with the page write protocol; a page that changed since the plan (also unsaved designer edits, which closing its tab " +
        "saves) stops the rename before anything moves. Runs as a dry run by default: it shows the move, the diff of every page it rewrites, " +
        "and references it cannot rewrite (a path spelled differently, scripts, stylesheets), which must be fixed by hand. ALWAYS show the dry " +
        "run to the user and ask before running it with dryRun=false and confirm=true. Needs Mode Ide, or ideMode='files' (Files mode, no " +
        "IDE; also for scratch:<id> projects): the files are moved (a function's staged copies written, the originals sent to the Recycle " +
        "Bin) and the .hmiproj, tchmiconfig.json and tsconfig entries renamed as TE2000 renames them, in one transaction.")]
    public static async Task<string> RenameHmiItem(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("The item to rename, e.g. 'Pages/Motors.content', 'Controls/Motor.usercontrol' or 'Functions/FormatSpeed.ts'.")] string path,
        [Description("The new path with the same extension, e.g. 'Pages/Drives.content' (rename) or 'Pages/Machine/Motors.content' (move). Missing folders are created.")] string newPath,
        [Description("Rewrite the pages that name the item (default true). false renames only and lists the references that now point nowhere.")] bool updateReferences = true,
        [Description("true (default): show the plan and diffs, change nothing.")] bool dryRun = true,
        [Description("Must be true to rename (with dryRun=false). Set it only after the user agreed to the dry run's plan.")] bool confirm = false,
        [Description(HmiAuthoringTools.IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = HmiAuthoringTools.FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = HmiAuthoringTools.Target(context);
        if (Refusal(session, safety, target, files.Use) is { } refusal)
            return result.Refuse(refusal);
        var host = ItemHosts(session)[target.Mode];
        var coordinator = HmiAuthoringTools.Coordinator(session, safety, files.Use);
        var directory = context.Project.Directory;

        HmiRenamePlan plan;
        HmiWorkspace workspace;
        try
        {
            var from = HmiPathPolicy.Resolve(directory, path);
            var to = HmiPathPolicy.Resolve(directory, newPath);
            workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
            plan = HmiItemLifecycle.PlanRename(workspace, from.Url, to.Url, updateReferences);
        }
        catch (ArgumentException ex) { return result.Refuse(ex.Message); }
        if (plan.Refusals.Count > 0)
            return result.Refuse(string.Join(" ", plan.Refusals));
        var item = plan.Item;
        var isFunction = item.Kind == HmiLifecycleKind.Function;
        var newIncludes = new[] { plan.NewUrl }.Concat(plan.NewDependents).Select(HmiPaths.ToInclude).ToList();

        IReadOnlyList<string> inTree, oldInTree;
        try
        {
            inTree = await host.InTreeAsync(directory, newIncludes, cancellationToken);
            oldInTree = await host.InTreeAsync(directory, [HmiPaths.ToInclude(item.Url)], cancellationToken);
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        var tree = files.Use ? "The .hmiproj" : "The XAE project tree";
        if (inTree.Count > 0)
            return result.Refuse($"{tree} already has {string.Join(", ", inTree)} (not on disk): remove that stale item {(files.Use ? "(validate_hmi_project names it)" : "in XAE")} first; nothing is renamed over it.");
        if (oldInTree.Count == 0)
            return result.Refuse($"'{item.Url}' is not an item of {(files.Use ? "the .hmiproj" : "the XAE project tree")} (only on disk), so {(files.Use ? "Files mode" : "TE2000")} cannot rename it.");

        // The pages to rewrite, with the hash each had when planned.
        var pageHashes = plan.Edits.ToDictionary(e => e.Page, e => HmiFileText.Read(HmiPaths.FullPath(directory, e.Page)).Sha256, StringComparer.OrdinalIgnoreCase);
        var verb = plan.SameFolder ? "rename" : "move";
        result.Changes.Add($"{verb} {item.Url} -> {plan.NewUrl}");
        foreach (var (old, @new) in item.Dependents.Zip(plan.NewDependents))
            result.Changes.Add($"{verb} {old} -> {@new}");
        if (plan.NewStartupView is { } newStartup)
            result.Changes.Add($"startupView: {workspace.Project.Config?.StartupView} -> {newStartup}");
        if (plan.NewLoginPage is { } newLogin)
            result.Changes.Add($"loginPage: {workspace.Project.Config?.LoginPage} -> {newLogin}");
        var renamesFunction = isFunction && !string.Equals(plan.NewQualifiedFunctionName, item.QualifiedFunctionName, StringComparison.Ordinal);
        if (renamesFunction)
            result.Changes.Add($"function {item.QualifiedFunctionName} -> {plan.NewQualifiedFunctionName} (in its .function.json and code)");
        foreach (var edit in plan.Edits)
            result.Changes.Add($"{edit.Page}: {edit.Rewritten} reference(s) ({string.Join(", ", edit.Places)})");
        foreach (var leftover in plan.Leftovers)
            result.Warnings.Add($"Not rewritten (fix by hand): {Describe(leftover)}");
        if (!updateReferences)
        {
            var references = isFunction
                ? HmiReferences.Find(workspace, HmiReferenceKind.Function, item.QualifiedFunctionName!)
                : HmiReferences.Find(workspace, item.Kind == HmiLifecycleKind.UserControl ? HmiReferenceKind.UserControl : HmiReferenceKind.Page, item.Url);
            foreach (var reference in references.Where(r => !r.Where.StartsWith("tchmiconfig", StringComparison.Ordinal)))
                result.Warnings.Add($"updateReferences=false: still names the old {(isFunction ? "function" : "path")}: {Describe(reference)}");
        }
        var mechanism = files.Use
            ? $"Files mode: {(plan.RenamesInPlace ? "files renamed on disk" : "staged copies written to the new path, originals sent to the Recycle Bin (backed up)")}, registries edited as TE2000 edits them"
            : plan.RenamesInPlace
            ? "ITcHmiItem.Name (rename in place)"
            : $"stage {(renamesFunction ? "copies with the new function name" : "copies")} + AddExistingItem_2 into {(plan.SameFolder ? "the same" : "the new")} folder" +
              $"{(plan.NewStartupView is not null || plan.NewLoginPage is not null ? " + ChangeStartupView/ChangeLoginPage to the copy" : "")}, then DeleteChild of the original (backed up)";

        if (dryRun)
        {
            result.DryRun = true;
            result.Files.Add(new HmiFileChange(item.Url, $"{verb} to {plan.NewUrl}", HmiFileText.Read(HmiPaths.FullPath(directory, item.Url)).Sha256, null,
                renamesFunction ? Diff(FunctionTexts(directory, plan, item.Url)) : null));
            foreach (var (old, @new) in item.Dependents.Zip(plan.NewDependents))
                result.Files.Add(new HmiFileChange(old, $"{verb} to {@new}", null, null, renamesFunction ? Diff(FunctionTexts(directory, plan, old)) : null));
            foreach (var edit in plan.Edits)
            {
                var text = workspace.Pages.First(p => p.Key.Equals(edit.Page, StringComparison.OrdinalIgnoreCase)).Value.Text;
                var rewritten = HmiItemLifecycle.RewritePage(plan, text).Text;
                result.Files.Add(new HmiFileChange(edit.Page, "modified", pageHashes[edit.Page], null, HmiUnifiedDiff.Create(text, rewritten, edit.Page)));
            }
            result.Registry = new
            {
                Mechanism = mechanism,
                Tchmiconfig = $"{item.Url} replaced by {plan.NewUrl} (IDE resync)",
            };
            result.Notes.Add("Dry run: nothing was renamed or rewritten. Show this plan to the user; run again with dryRun=false and confirm=true only after they agree.");
            return result.Serialize();
        }
        if (!confirm)
            return result.Refuse("confirm=true is required to rename (with dryRun=false). Show the dry run to the user and ask first" +
                                 (plan.RenamesInPlace ? "." : ": the original is removed with DeleteChild, which is permanent apart from the backup."));

        var audit = safety.CheckAutomationOperation("HmiRename", $"{context.Project.Name}/{item.Url} -> {plan.NewUrl}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var collector = files.Use ? HmiErrorCollector.None : await HmiErrorCollector.StartAsync(session, cancellationToken);
        var watched = HmiAuthoringTools.WatchedFiles(directory);
        var xaePid = files.Use ? null : await session.GetXaeProcessIdAsync(cancellationToken);

        // Close the tabs of the item and of every page to rewrite before anything moves: a dirty tab is saved by the
        // close, which changes that page; the rename then stops here instead of moving the item and failing the rewrite.
        try
        {
            foreach (var file in item.Files.Concat(plan.Edits.Select(e => e.Page)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var full = HmiPaths.FullPath(directory, file);
                if (File.Exists(full) && await host.CloseTabAsync(full, CancellationToken.None))
                    result.Notes.Add($"Closed '{file}' in XAE before the rename (unsaved changes were saved first).");
            }
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        var changed = plan.Edits.Where(e => HmiFileText.Read(HmiPaths.FullPath(directory, e.Page)).Sha256 != pageHashes[e.Page]).Select(e => e.Page).ToList();
        if (changed.Count > 0)
        {
            result.Conflict = true;
            if (changed.Count == 1)
                result.CurrentHash = HmiFileText.Read(HmiPaths.FullPath(directory, changed[0])).Sha256;
            return result.Refuse($"{string.Join(", ", changed)} changed since the plan (unsaved designer edits were saved when the tab closed, or another edit). " +
                                 "Nothing was renamed. Run the dry run again and show the new plan to the user.");
        }

        HmiTrashEntry backup;
        try { backup = HmiTrash.Backup(directory, context.Project.Name, verb, item.Files); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result.Refuse($"The backup failed ({ex.Message}); nothing was renamed.");
        }
        var hashBefore = HmiFileText.Read(HmiPaths.FullPath(directory, item.Url)).Sha256;
        var configChange = plan.NewStartupView is not null || plan.NewLoginPage is not null
            ? new HmiConfigChange(plan.NewStartupView, null, null, plan.NewLoginPage)
            : null;

        HmiIdeMoveOutcome outcome;
        string? stage = null;
        try
        {
            result.MayHaveApplied = true;
            if (plan.RenamesInPlace)
            {
                outcome = await host.RenameAsync(directory, HmiPaths.ToInclude(item.Url), HmiPaths.ToInclude(plan.NewUrl), configChange, cancellationToken);
                // TE2000 renames a user control's .usercontrol.json with it; rename a dependent it left behind.
                foreach (var (old, @new) in item.Dependents.Zip(plan.NewDependents))
                {
                    if (File.Exists(HmiPaths.FullPath(directory, @new)) || !File.Exists(HmiPaths.FullPath(directory, old)))
                        continue;
                    await host.RenameAsync(directory, HmiPaths.ToInclude(old), HmiPaths.ToInclude(@new), null, cancellationToken);
                    result.Notes.Add($"Renamed the dependent '{old}' separately.");
                }
            }
            else
            {
                stage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-stage", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                var staged = Path.Combine(stage, Path.GetFileName(plan.NewUrl));
                StageCopy(directory, plan, item.Url, staged);
                var stagedDependents = new List<string>();
                foreach (var (old, @new) in item.Dependents.Zip(plan.NewDependents))
                {
                    var copy = Path.Combine(stage, Path.GetFileName(@new));
                    StageCopy(directory, plan, old, copy);
                    stagedDependents.Add(copy);
                }
                outcome = await host.MoveAsync(directory, HmiPaths.ToInclude(item.Url), item.Dependents.Select(HmiPaths.ToInclude).ToList(),
                    HmiPaths.ToInclude(plan.NewUrl), staged, stagedDependents, configChange, cancellationToken);
                if (outcome.FoldersAdded.Count > 0)
                    result.Changes.Add($"added folder(s) {string.Join(", ", outcome.FoldersAdded)}");
            }
        }
        catch (HmiIdeBlockedException blocked)
        {
            result.Notes.Add($"Backup of the original: {backup.Folder}");
            return result.Block(blocked, mayHaveApplied: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or HmiEditException)
        {
            result.MayHaveApplied = files.Use && !ex.Message.Contains("could not be put back", StringComparison.Ordinal) ? null : true;
            result.Reason = $"{(files.Use ? "Files mode" : "TE2000")} did not {verb} '{item.Url}': {ex.Message} Check the project with list_hmi_items; the original is backed up in {backup.Folder}.";
            result.Registry = new { Backup = backup.Folder };
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
            return result.Serialize();
        }
        finally
        {
            if (stage is not null)
                try { Directory.Delete(stage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        if (outcome.LastError is { } lastError)
            result.Warnings.Add("TE2000 reported: " + lastError);

        // From here on the item has moved: nothing may escape as a bare tool error, every failure is reported with
        // the backup and what is left to fix.
        try
        {
            return await FinishRenameAsync();
        }
        catch (HmiIdeBlockedException blocked)
        {
            result.Notes.Add($"Backup of the original: {backup.Folder}");
            return result.Block(blocked, mayHaveApplied: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Applied = false;
            result.MayHaveApplied = true;
            result.Reason = $"The {verb} to '{plan.NewUrl}' was made, but finishing it failed: {ex.Message} The original is backed up in {backup.Folder}. " +
                            "Check the references with find_hmi_references and the registries with validate_hmi_project.";
            result.Registry = new { Backup = backup.Folder };
            return result.Serialize();
        }

        async Task<string> FinishRenameAsync()
        {
            var newFull = HmiPaths.FullPath(directory, plan.NewUrl);
            if (!await WaitWatchingAsync(() => File.Exists(newFull), TimeSpan.FromSeconds(15), xaePid, cancellationToken))
            {
                result.Reason = $"TE2000 accepted the {verb} but '{plan.NewUrl}' did not appear on disk; the original is backed up in {backup.Folder}.";
                result.Registry = new { Backup = backup.Folder };
                result.IdeErrors = await collector.DeltaAsync(cancellationToken);
                return result.Serialize();
            }
            result.Files.Add(new HmiFileChange(item.Url, "removed (" + verb + "d)", hashBefore, null, null));
            result.Files.Add(new HmiFileChange(plan.NewUrl, verb + "d from " + item.Url, null, HmiFileText.Read(newFull).Sha256, null));

            // A function's compiled output is not a project item: the new one is the old one with the new name (a
            // build regenerates it), the old one goes (it is in the backup).
            if (isFunction)
                MoveGenerated(directory, plan, result);

            // The startup view and login page were moved by the IDE call; check, and retry once through set config.
            // In Files mode they were written with the registries; the check below reads them back from disk.
            if (configChange is not null && !files.Use)
                await CheckConfigAsync(session, directory, plan, result, cancellationToken);
            else if (configChange is not null)
                CheckConfigOnDisk(context, plan, result);

            // References through the page protocol, on each page's fresh text.
            var rewrittenTotal = 0;
            var failed = new List<string>();
            foreach (var edit in plan.Edits)
            {
                var page = HmiPathPolicy.Resolve(directory, edit.Page);
                try
                {
                    var write = await coordinator.WriteFileLockedAsync(target, page, pageHashes[edit.Page], text =>
                    {
                        var rewrite = HmiItemLifecycle.RewritePage(plan, text);
                        return new HmiTransform(rewrite.Text, [], [$"{edit.Page}: {rewrite.Rewritten} reference(s) to {(isFunction ? plan.NewQualifiedFunctionName : plan.NewUrl)}"]);
                    }, new HmiWriteOptions(DryRun: false), cancellationToken);
                    if (write.File is { } file)
                        result.Files.Add(file);
                    if (write.Applied)
                        rewrittenTotal += edit.Rewritten;
                    else
                        failed.Add($"{edit.Page} ({write.Reason ?? (write.Conflict ? "changed since the plan" : "not written")})");
                    result.Notes.AddRange(write.Notes);
                }
                catch (HmiIdeBlockedException) { throw; }
                catch (Exception ex) when (ex is HmiEditException or InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
                {
                    failed.Add($"{edit.Page} ({ex.Message})");
                }
            }

            await Ide(result, "save the project", async () =>
            {
                if (!await host.SaveAsync(context.Project.HmiprojPath, cancellationToken))
                    result.Warnings.Add("The HMI project was not found among the solution's projects to save; save the project in XAE (save_project).");
            });

            // Verify from disk.
            var registryKey = item.Kind switch
            {
                HmiLifecycleKind.View => "views",
                HmiLifecycleKind.Content => "content",
                HmiLifecycleKind.UserControl => "userControls",
                HmiLifecycleKind.Function => "userFunctions",
                _ => null,
            };
            string Registered(string url) => isFunction ? url[..^Path.GetExtension(url).Length] + ".js" : url;
            (bool NewListed, bool OldListed, bool NewInConfig, bool OldInConfig) State()
            {
                var model = HmiProject.Load(context.Project.HmiprojPath);
                bool Item(string u) => model.Items.Any(i => i.Url.Equals(u, StringComparison.OrdinalIgnoreCase));
                if (registryKey is null)
                    return (Item(plan.NewUrl), Item(item.Url), true, false);
                var list = (item.Kind switch
                {
                    HmiLifecycleKind.View => model.Config?.Views,
                    HmiLifecycleKind.Content => model.Config?.Content,
                    HmiLifecycleKind.Function => model.Config?.UserFunctions,
                    _ => model.Config?.UserControls,
                }) ?? [];
                bool Config(string u) => list.Any(l => HmiPaths.ToUrl(l).TrimStart('/').Equals(Registered(u), StringComparison.OrdinalIgnoreCase));
                return (Item(plan.NewUrl), Item(item.Url), Config(plan.NewUrl), Config(item.Url));
            }
            var state = (NewListed: false, OldListed: true, NewInConfig: false, OldInConfig: true);
            bool Done() => state.NewListed && !state.OldListed && state.NewInConfig && !state.OldInConfig;
            await WaitWatchingAsync(() => { state = State(); return Done(); }, TimeSpan.FromSeconds(20), xaePid, cancellationToken);
            if (!Done() && !files.Use)
            {
                await Ide(result, "resync the registries", () => host.ResyncAsync(directory, cancellationToken));
                await Ide(result, "save the project", () => host.SaveAsync(context.Project.HmiprojPath, cancellationToken));
                await WaitWatchingAsync(() => { state = State(); return Done(); }, TimeSpan.FromSeconds(10), xaePid, cancellationToken);
            }
            var oldOnDisk = File.Exists(HmiPaths.FullPath(directory, item.Url));
            var origin = HmiPreviewTools.Origin(context);
            var http = origin is null ? "no engineering server listening on a loopback address" : await HmiAuthoringTools.HttpStatusAsync(origin, Registered(plan.NewUrl), cancellationToken);
            var after = HmiWorkspace.Load(context.Project.HmiprojPath);
            var leftovers = (isFunction
                    ? HmiReferences.Find(after, HmiReferenceKind.Function, item.QualifiedFunctionName!).Where(_ => renamesFunction)
                    : HmiReferences.Find(after, item.Kind == HmiLifecycleKind.UserControl ? HmiReferenceKind.UserControl : HmiReferenceKind.Page, item.Url))
                .Where(r => !r.Where.StartsWith("tchmiconfig", StringComparison.Ordinal)).Select(Describe).ToList();
            result.Registry = new
            {
                Backup = backup.Folder,
                Mechanism = mechanism,
                Hmiproj = state.NewListed && !state.OldListed ? "lists the new path only" : $"STALE_REGISTRY_ENTRY: new {(state.NewListed ? "listed" : "MISSING")}, old {(state.OldListed ? "STILL LISTED" : "gone")}",
                Tchmiconfig = registryKey is null
                    ? "no registry list for this kind of file"
                    : state.NewInConfig && !state.OldInConfig ? $"lists the new path in {registryKey}" : $"STALE_REGISTRY_ENTRY: new {(state.NewInConfig ? "listed" : "MISSING")}, old {(state.OldInConfig ? "STILL LISTED" : "gone")} in {registryKey}",
                OldFile = oldOnDisk ? "STILL ON DISK" : "gone",
                ReferencesRewritten = rewrittenTotal,
                ReferencesNotRewritten = NullIfEmpty(failed),
                ReferencesLeft = NullIfEmpty(leftovers),
                Http = http,
            };
            if (!Done())
                result.Warnings.Add("STALE_REGISTRY_ENTRY: the registries do not show the rename yet; " +
                                    (files.Use ? "run validate_hmi_project." : "save the project in XAE (save_project) and run validate_hmi_project."));
            if (leftovers.Count > 0)
                result.Warnings.Add($"{leftovers.Count} place(s) still name '{(isFunction ? item.QualifiedFunctionName : item.Url)}' (Registry.ReferencesLeft): fix them with edit_hmi_page.");
            if (host is HmiFilesItemHost filesHost)
            {
                result.Files.AddRange(filesHost.Written);
                if (filesHost.DeletedPermanently.Count > 0)
                    result.Warnings.Add($"The drive has no Recycle Bin, so the original was deleted permanently; the backup is in {backup.Folder}.");
            }
            else
                foreach (var side in HmiAuthoringTools.SideEffects(directory, watched))
                    result.Files.Add(side);
            result.Sha256 = HmiFileText.Read(newFull).Sha256;
            result.PreviewUrl = origin is null || !item.IsPage ? null : origin + "/engineering.html?TargetPartial=" + Uri.EscapeDataString(plan.NewUrl).Replace("%2F", "/", StringComparison.Ordinal);
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
            if (failed.Count > 0)
            {
                // The item moved, but these pages still name the old path: a partial result, never Applied.
                result.Applied = false;
                result.MayHaveApplied = true;
                result.Reason = $"'{item.Url}' was {verb}d to '{plan.NewUrl}', but the references in {failed.Count} page(s) were not rewritten and now point at the old " +
                                $"{(isFunction ? "function name" : "path")}: {string.Join("; ", failed)}. Fix them with edit_hmi_page, or roll back with rename_hmi_item " +
                                $"path='{plan.NewUrl}' newPath='{item.Url}' (the original is backed up in {backup.Folder}).";
                return result.Serialize();
            }
            result.Applied = true;
            result.MayHaveApplied = null;
            return result.Serialize();
        }
    }

    /// <summary>
    /// The text an item file has after the rename: a function's .ts, .js and .function.json carry the new name; any
    /// other file is copied as it is (null). Reads <paramref name="source"/> fresh from disk.
    /// </summary>
    private static (string Url, string Before, string After)? FunctionTexts(string directory, HmiRenamePlan plan, string source)
    {
        var item = plan.Item;
        if (item.Kind != HmiLifecycleKind.Function || plan.NewFunctionName is not { } newName || item.FunctionName is not { } oldName || oldName == newName)
            return null;
        var full = HmiPaths.FullPath(directory, source);
        var before = HmiFileText.Read(full).Text;
        var oldStem = Path.GetFileName(item.Url[..^Path.GetExtension(item.Url).Length]);
        var newStem = Path.GetFileName(plan.NewUrl[..^Path.GetExtension(plan.NewUrl).Length]);
        var after = source.EndsWith(".function.json", StringComparison.OrdinalIgnoreCase)
            ? HmiFunctionRename.RewriteDescription(before, oldName, newName, oldStem, newStem).Text
            : source.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                ? HmiFunctionRename.RewriteScript(before, oldName, newName, item.FunctionNamespace).Text
                : before;
        return (source, before, after);
    }

    private static string? Diff((string Url, string Before, string After)? texts)
        => texts is { } t && t.Before != t.After ? HmiUnifiedDiff.Create(t.Before, t.After, t.Url) : null;

    /// <summary>Copies an item file to the stage, with a function's new name written into it (encoding kept).</summary>
    private static void StageCopy(string directory, HmiRenamePlan plan, string source, string staged)
    {
        var full = HmiPaths.FullPath(directory, source);
        if (FunctionTexts(directory, plan, source) is { } texts && texts.Before != texts.After)
        {
            var file = HmiFileText.Read(full);
            File.WriteAllBytes(staged, file.Encode(texts.After));
        }
        else
            File.Copy(full, staged);
    }

    /// <summary>
    /// A renamed function's compiled .js: written next to the new .ts with the new name (a build regenerates it, but
    /// until then the function stays loadable); the old .js, .js.map and .d.ts are removed (they are in the backup).
    /// </summary>
    private static void MoveGenerated(string directory, HmiRenamePlan plan, Result result)
    {
        var item = plan.Item;
        var oldStem = item.Url[..^Path.GetExtension(item.Url).Length];
        var newStem = plan.NewUrl[..^Path.GetExtension(plan.NewUrl).Length];
        foreach (var generated in item.Generated)
        {
            var full = HmiPaths.FullPath(directory, generated);
            try
            {
                if (!File.Exists(full))
                    continue;
                if (generated.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                {
                    var target = HmiPaths.FullPath(directory, newStem + generated[oldStem.Length..]);
                    if (!File.Exists(target))
                    {
                        var file = HmiFileText.Read(full);
                        var text = FunctionTexts(directory, plan, generated)?.After ?? file.Text;
                        File.WriteAllBytes(target, file.Encode(text));
                    }
                }
                File.Delete(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Warnings.Add($"'{generated}' (compiled output) could not be moved: {ex.Message}");
            }
        }
        if (item.Generated.Count > 0)
            result.Notes.Add("The compiled .js was carried over with the new name; run build_hmi_project to regenerate the compiler output (.js.map, .d.ts).");
    }

    /// <summary>Checks that the IDE took the new startup view and login page; retries once through set config, else warns.</summary>
    private static async Task CheckConfigAsync(XaeShellSession session, string directory, HmiRenamePlan plan, Result result, CancellationToken ct)
    {
        static bool Same(string? a, string? b) => b is null || (a is not null && a.Trim().TrimStart('/').Equals(b.Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase));
        HmiConfigValues? values = null;
        await Ide(result, "read the startup view and login page", async () => values = await session.GetHmiConfigValuesAsync(directory, ct));
        if (values is not null && Same(values.StartupView, plan.NewStartupView) && Same(values.LoginPage, plan.NewLoginPage))
        {
            result.Notes.Add($"{(plan.NewStartupView is not null ? $"Startup view is '{values.StartupView}'. " : "")}{(plan.NewLoginPage is not null ? $"Login page is '{values.LoginPage}'." : "")}".Trim());
            return;
        }
        await Ide(result, "set the startup view or login page", async () =>
            values = await session.SetHmiConfigAsync(directory, new HmiConfigChange(plan.NewStartupView, null, null, plan.NewLoginPage), ct));
        if (values is null || !Same(values.StartupView, plan.NewStartupView) || !Same(values.LoginPage, plan.NewLoginPage))
            result.Warnings.Add($"The IDE does not report the new {(plan.NewStartupView is not null ? $"startup view '{plan.NewStartupView}' (it reads '{values?.StartupView}')" : $"login page '{plan.NewLoginPage}' (it reads '{values?.LoginPage}')")}. " +
                                "Set it with set_hmi_project_config.");
    }

    /// <summary>Files mode: the startup view and login page were written with the registries; read them back from disk.</summary>
    private static void CheckConfigOnDisk(HmiTools.HmiContext context, HmiRenamePlan plan, Result result)
    {
        var config = HmiProject.Load(context.Project.HmiprojPath).Config;
        static bool Same(string? a, string? b) => b is null || (a is not null && a.Trim().TrimStart('/').Equals(b.Trim().TrimStart('/'), StringComparison.OrdinalIgnoreCase));
        if (Same(config?.StartupView, plan.NewStartupView) && Same(config?.LoginPage, plan.NewLoginPage))
            result.Notes.Add($"{(plan.NewStartupView is not null ? $"Startup view is '{config?.StartupView}'. " : "")}{(plan.NewLoginPage is not null ? $"Login page is '{config?.LoginPage}'." : "")}".Trim());
        else
            result.Warnings.Add($"tchmiconfig.json does not have the new {(plan.NewStartupView is not null ? $"startup view '{plan.NewStartupView}'" : $"login page '{plan.NewLoginPage}'")}; set it with set_hmi_project_config.");
    }

    /// <summary>
    /// Runs an IDE call after the point of no return: a dialog still stops the tool (as Blocked); any other failure
    /// becomes a warning, so the report with the backup and what is left to fix still reaches the agent.
    /// </summary>
    private static async Task Ide(Result result, string what, Func<Task> call)
    {
        try { await call(); }
        catch (HmiIdeBlockedException) { throw; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            result.Warnings.Add($"Could not {what} in XAE: {ex.Message}");
        }
    }

    // --- build_hmi_project ----------------------------------------------------------------------------------

    [McpServerTool(Name = "build_hmi_project"), Description(
        "Builds the TwinCAT HMI project in the attached XAE (TE2000's ITcHmiProject.Build with updateUi=false; DTE BuildProject when that is not " +
        "available) under the dialog watchdog, and returns the Error List entries and 'TwinCAT HMI' output lines the build added (NewErrors, " +
        "NewWarnings) plus every error and warning the Error List now shows for the project. Compiles TypeScript and writes the build output " +
        "(bin); it never publishes, activates or downloads anything. Use it after script changes or before handing the project back; a preview " +
        "does not need a build for page edits. Needs Mode Ide.")]
    public static async Task<string> BuildHmiProject(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Solution configuration, e.g. 'Release' or 'Debug'. Omit for the active one.")] string? configuration = null,
        [Description("true: report what would be built, build nothing.")] bool dryRun = false,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var target = HmiAuthoringTools.Target(context);
        if (IdeOnlyRefusal(session, safety, target, "Building the HMI project") is { } refusal)
            return result.Refuse(refusal);
        result.Changes.Add($"build {context.Project.Name}{(configuration is { Length: > 0 } c ? $" ({c})" : "")}");
        if (dryRun)
        {
            result.DryRun = true;
            result.Notes.Add("Dry run: nothing was built.");
            return result.Serialize();
        }
        var audit = safety.CheckAutomationOperation("HmiBuild", $"{context.Project.Name}{(configuration is { Length: > 0 } cfg ? " " + cfg : "")}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using var gate = await HmiWriteCoordinator.LockAsync(context.Project.Directory, cancellationToken);
        HmiIdeMessages before;
        try { before = await session.ReadIdeMessagesAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { before = new HmiIdeMessages([], null, [ex.Message]); }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        (bool Succeeded, string Mechanism, string? LastError) build;
        try
        {
            result.MayHaveApplied = true;
            build = await session.BuildHmiProjectAsync(context.Project.Directory, context.Project.HmiprojPath, configuration, cancellationToken);
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
        // Right after a build the IDE rejects calls for a moment (RPC_E_CALL_REJECTED on the output pane): read again
        // until the Error List and the pane can be read.
        try { await SettleAsync(session, await session.GetXaeProcessIdAsync(cancellationToken), cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
        var after = await session.ReadIdeMessagesAsync(cancellationToken);
        var report = BuildReport(before, after, context.Project.Name);
        result.Applied = true;
        result.MayHaveApplied = null;
        if (build.LastError is { } lastError)
            result.Warnings.Add("TE2000 reported: " + lastError);
        result.Registry = new
        {
            Succeeded = build.Succeeded && report.NewErrors.Count == 0,
            BuildCallResult = build.Succeeded,
            build.Mechanism,
            Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
            report.NewErrors,
            report.NewWarnings,
            report.Errors,
            report.Warnings,
            Output = NullIfEmpty(report.Output),
            Problems = NullIfEmpty(after.Problems),
        };
        if (!build.Succeeded)
            result.Reason = report.Errors.Count > 0 ? $"The build failed with {report.Errors.Count} error(s)." : "The build call reported failure; see Registry.Output and the Error List in XAE.";
        return result.Serialize();
    }

    /// <summary>One Error List entry, structured.</summary>
    internal sealed record BuildMessage(string Severity, string Description, string? File, int? Line, string? Project);

    internal sealed record BuildMessages(IReadOnlyList<BuildMessage> NewErrors, IReadOnlyList<BuildMessage> NewWarnings,
        IReadOnlyList<BuildMessage> Errors, IReadOnlyList<BuildMessage> Warnings, IReadOnlyList<string> Output);

    /// <summary>
    /// The entries a build added to the Error List (a multiset difference, so an entry that was there before and is
    /// still there is not new), every current error and warning of the project (or without a project), and the
    /// "TwinCAT HMI" output lines it added.
    /// </summary>
    internal static BuildMessages BuildReport(HmiIdeMessages before, HmiIdeMessages after, string projectName)
    {
        static BuildMessage Map(BuildErrorInfo e) => new(e.Severity, e.Description, e.FileName is { Length: > 0 } f ? f : null, e.Line > 0 ? e.Line : (int?)null, e.Project is { Length: > 0 } p ? p : null);
        static string Key(BuildErrorInfo e) => $"{e.Severity}|{e.Description}|{e.FileName}|{e.Line}|{e.Project}";
        var previous = before.ErrorList.GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        var added = new List<BuildErrorInfo>();
        foreach (var entry in after.ErrorList)
        {
            if (previous.TryGetValue(Key(entry), out var count) && count > 0)
                previous[Key(entry)] = count - 1;
            else
                added.Add(entry);
        }
        bool Ours(BuildErrorInfo e) => e.Project is not { Length: > 0 } p || p.Equals(projectName, StringComparison.OrdinalIgnoreCase)
                                       || Path.GetFileNameWithoutExtension(p).Equals(projectName, StringComparison.OrdinalIgnoreCase);
        static bool Is(BuildErrorInfo e, string severity) => e.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase);
        var output = new List<string>();
        if (after.OutputPane is { Length: > 0 } pane)
        {
            var old = before.OutputPane ?? "";
            var text = pane.StartsWith(old, StringComparison.Ordinal) ? pane[old.Length..] : pane;
            output.AddRange(text.Split('\n').Select(l => l.TrimEnd('\r').Trim()).Where(l => l.Length > 0).TakeLast(40));
        }
        return new BuildMessages(
            added.Where(e => Is(e, "Error")).Select(Map).ToList(),
            added.Where(e => Is(e, "Warning")).Select(Map).ToList(),
            after.ErrorList.Where(e => Is(e, "Error") && Ours(e)).Select(Map).Take(100).ToList(),
            after.ErrorList.Where(e => Is(e, "Warning") && Ours(e)).Select(Map).Take(100).ToList(),
            output);
    }

    // --- manage_hmi_packages --------------------------------------------------------------------------------

    /// <summary>Packages every HMI project needs: the framework, the server, the TypeScript build and the standard controls and functions.</summary>
    internal static readonly string[] CorePackages =
    [
        HmiPackages.FrameworkId, HmiPackages.ServerEngineeringId, "Beckhoff.TwinCAT.HMI.Server", "Microsoft.TypeScript.MSBuild",
        "Beckhoff.TwinCAT.HMI.Controls", "Beckhoff.TwinCAT.HMI.Functions",
    ];

    [McpServerTool(Name = "manage_hmi_packages"), Description(
        "TwinCAT HMI NuGet packages. action=list (read-only, any mode): packages.config with the restore state, the versions each package has " +
        "offline (local feeds such as TE2000's C:\\ProgramData\\Beckhoff\\NuGetPackages, the Packages folder, the NuGet cache), NewerLocal, version " +
        "skew and the configured package sources (names and locations only). action=add|update|remove changes a package through the attached " +
        "XAE (TE2000's AddNuGetPackage / RemoveNuGetPackage, Mode Ide only) under the dialog watchdog: a licence or other prompt is reported as " +
        "Blocked and never answered. add/update need a version; the source must be a package source already configured for the project (a local " +
        "one is picked when it has the version); nothing is downloaded from a source that is not configured. Afterwards the tool waits for the " +
        "engineering server to listen again, verifies packages.config and drops the control catalog cache. action=restore restores pinned packages " +
        "that are missing (TE2000 has no restore call: it explains how). action=remove refuses core packages (framework, server, standard " +
        "controls and functions), lists the pages that use the package's controls or functions and the pinned packages that depend on it, and " +
        "refuses while there are any unless force=true. Runs as a dry run by default; changing packages restarts the engineering server and regenerates schemas and tsconfig, so " +
        "ALWAYS ask the user before running add, update or remove with dryRun=false.")]
    public static async Task<string> ManageHmiPackages(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("list, restore, add, update or remove.")] string action = "list",
        [Description("Package id for add/update/remove, e.g. 'Beckhoff.TwinCAT.HMI.PDFViewer'.")] string? id = null,
        [Description("Version for add/update, e.g. '14.6.4' (see LocalVersions in action=list).")] string? version = null,
        [Description("Package source name or location for add/update; must be a configured source. Omit to use a local source that has the version.")] string? source = null,
        [Description("true (default): show what would change, change nothing. Ignored for list.")] bool dryRun = true,
        [Description("remove only: remove although pages still use the package's controls or functions (they break). Only after asking the user.")] bool force = false,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var verb = action.Trim().ToLowerInvariant();
        if (verb is not ("list" or "restore" or "add" or "update" or "remove"))
            throw new ArgumentException("action must be list, restore, add, update or remove.");
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var directory = context.Project.Directory;
        var inventory = HmiPackageInventory.Read(directory);
        IReadOnlyList<HmiIdeNuGetSource>? ideSources = null;
        if (context.Mode == HmiTools.HmiMode.Ide)
        {
            try { ideSources = await session.GetHmiNuGetSourcesAsync(directory, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException and not HmiIdeBlockedException) { }
        }

        if (verb == "list")
        {
            return JsonSerializer.Serialize(new
            {
                Mode = context.Mode.ToString(),
                Project = context.Project.Name,
                inventory.PackagesConfig,
                inventory.PackagesFolder,
                inventory.FrameworkVersion,
                inventory.RestoreNeeded,
                Packages = inventory.Packages.Select(p => new
                {
                    p.Id,
                    p.Version,
                    p.Restored,
                    DevelopmentDependency = p.DevelopmentDependency ? true : (bool?)null,
                    LocalVersions = p.LocalVersions.Take(12).ToList(),
                    p.NewerLocal,
                }),
                Sources = inventory.Sources.Select(s => new { s.Name, s.Source, s.IsLocal, Exists = s.IsLocal ? s.Exists : (bool?)null, s.Enabled }),
                IdeSources = ideSources?.Select(s => new { s.Name, Source = HmiPackageInventory.RedactSource(s.Source) }),
                Skew = NullIfEmpty(inventory.Skew),
                Issues = NullIfEmpty(inventory.Issues),
                Hint = inventory.RestoreNeeded
                    ? "Some pinned packages are not restored: the control catalog lacks their controls. action=restore, or open the project in XAE (it restores on load)."
                    : null,
            }, Json);
        }

        var result = new Result(context);
        var target = HmiAuthoringTools.Target(context);
        if (verb == "restore")
        {
            var missing = inventory.Packages.Where(p => !p.Restored).ToList();
            if (missing.Count == 0)
            {
                result.Notes.Add("Every pinned package is restored; nothing to do.");
                return result.Serialize();
            }
            result.Changes.AddRange(missing.Select(p => $"restore {p.Id} {p.Version}"));
            if (Refusal(session, safety, target) is { } restoreRefusal)
                return result.Refuse(context.Mode == HmiTools.HmiMode.Files
                    ? "No IDE has the project open: restore the pinned packages with restore_hmi_packages (nuget.exe, no IDE). Opening the solution in XAE also restores them on load, but ask the user first: that starts an engineering server that connects to the PLC."
                    : restoreRefusal);
            return result.Refuse("TE2000's automation interface has no restore call. The IDE restores pinned packages when the project is loaded and on build: run build_hmi_project, " +
                                 "or close and reopen the solution. Without an IDE, restore_hmi_packages restores them with nuget.exe.");
        }

        if (IdeOnlyRefusal(session, safety, target, "Adding, updating and removing packages", " (restore_hmi_packages restores the pinned packages without an IDE)") is { } refusal)
            return result.Refuse(refusal);
        if (string.IsNullOrWhiteSpace(id) || !Regex.IsMatch(id.Trim(), @"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,99}$"))
            return result.Refuse("id is required: the package id, e.g. 'Beckhoff.TwinCAT.HMI.PDFViewer'.");
        id = id.Trim();
        var pinned = inventory.Packages.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        string? chosenSource = null, shownSource = null;
        object? removal = null;
        switch (verb)
        {
            case "add" when pinned is not null:
                return result.Refuse($"{pinned.Id} {pinned.Version} is already installed; use action=update to change its version.");
            case "update" when pinned is null:
                return result.Refuse($"{id} is not installed; use action=add.");
            case "remove" when pinned is null:
                return result.Refuse($"{id} is not installed.");
            case "remove" when CorePackages.Contains(pinned!.Id, StringComparer.OrdinalIgnoreCase):
                return result.Refuse($"{pinned.Id} is a core package of the HMI project; removing it breaks the project. It is never removed by this tool.");
        }
        if (verb is "add" or "update")
        {
            if (string.IsNullOrWhiteSpace(version) || !Regex.IsMatch(version.Trim(), @"^\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?$"))
                return result.Refuse("version is required for add and update, e.g. '14.6.4' (LocalVersions in action=list shows what is available offline).");
            version = version.Trim();
            if (pinned is not null && HmiPackageInventory.Compare(pinned.Version, version) == 0)
                return result.Refuse($"{pinned.Id} is already at {version}.");
            // Source is what may be printed (credentials removed); Location is what the IDE call gets.
            var configured = inventory.Sources.Where(s => s.Enabled).Select(s => (s.Name, s.Source, s.Location, s.IsLocal, s.Exists))
                .Concat((ideSources ?? []).Select(s => (s.Name, Source: HmiPackageInventory.RedactSource(s.Source), Location: s.Source, IsLocal: IsLocalSource(s.Source),
                    Exists: IsLocalSource(s.Source) && Directory.Exists(s.Source))))
                .ToList();
            if (source is { Length: > 0 })
            {
                var match = configured.FirstOrDefault(s => s.Name.Equals(source.Trim(), StringComparison.OrdinalIgnoreCase) || SameSource(s.Location, source.Trim()) || SameSource(s.Source, source.Trim()));
                if (match.Name is null)
                    return result.Refuse($"'{source}' is not a package source configured for this project (configured: {string.Join(", ", configured.Select(s => s.Name).Distinct())}). " +
                                         "Packages are only installed from configured sources.");
                if (match.IsLocal && !HmiPackageInventory.LocalVersions(id, [match.Location], null, null).Contains(version, StringComparer.OrdinalIgnoreCase))
                    return result.Refuse($"The local source '{match.Name}' ({match.Source}) has no {id} {version}.");
                if (!match.IsLocal)
                    result.Warnings.Add($"'{match.Name}' is an online source: TE2000 downloads {id} {version} from {match.Source}. Make sure the user agreed to that.");
                chosenSource = match.Location;
                shownSource = match.Source;
            }
            else
            {
                var local = configured.FirstOrDefault(s => s.IsLocal && s.Exists && HmiPackageInventory.LocalVersions(id, [s.Location], null, null).Contains(version, StringComparer.OrdinalIgnoreCase));
                if (local.Name is null)
                    return result.Refuse($"No configured local source has {id} {version} (offline versions: {string.Join(", ", (pinned is null ? HmiPackageInventory.LocalVersions(id, inventory.Sources.Where(s => s.IsLocal && s.Exists).Select(s => s.Source), inventory.PackagesFolder, null) : inventory.Packages.First(p => p == pinned).LocalVersions).DefaultIfEmpty("none"))}). " +
                                         "Pass source= with a configured online source only if the user agreed to download it.");
                chosenSource = local.Location;
                shownSource = local.Source;
            }
            result.Changes.Add(verb == "add" ? $"add {id} {version} from {shownSource}" : $"update {id} {pinned!.Version} -> {version} from {shownSource}");
        }
        else
        {
            result.Changes.Add($"remove {id} {pinned!.Version}");
            // What the removal breaks: pages that place the package's controls or call its functions, and packages that need it.
            var usage = HmiPackageUsage.Find(HmiWorkspace.Load(context.Project.HmiprojPath), pinned.Id);
            var uses = usage.Uses.Select(u => $"{u.Page}{(u.Line > 0 ? ":" + u.Line : "")}{(u.ControlId is { } c ? " " + c : "")}: {u.What}").ToList();
            removal = new { UsedBy = NullIfEmpty(uses), DependentPackages = NullIfEmpty(usage.Dependents), ControlsKnown = usage.Known };
            if (!usage.Known)
                result.Warnings.Add($"{pinned.Id} is not restored, so its controls and functions are unknown and pages that use them cannot be listed.");
            if (usage.Dependents.Count > 0)
                return Refused(result, removal, $"{pinned.Id} is needed by {string.Join(", ", usage.Dependents)}; remove or update those first.");
            if (uses.Count > 0 && !force)
                return Refused(result, removal, $"{uses.Count} place(s) use controls or functions of {pinned.Id} (listed in Registry.UsedBy); removing it breaks them. " +
                                                "Remove those first (edit_hmi_page), or, only if the user agrees, pass force=true.");
            if (uses.Count > 0)
                result.Warnings.Add($"force=true: {uses.Count} place(s) use {pinned.Id} and will break: {string.Join("; ", uses.Take(5))}{(uses.Count > 5 ? " ..." : "")}");
        }
        result.Registry = new
        {
            PackagesConfig = "rewritten by TE2000",
            Expected = "TE2000 restores the package, regenerates tsconfig, the schemas and the server's virtual directories, and restarts the engineering server",
            Removal = removal,
        };
        if (dryRun)
        {
            result.DryRun = true;
            result.Notes.Add("Dry run: nothing was changed. Ask the user before running it with dryRun=false: the engineering server restarts and the IDE rewrites project files.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiPackage", $"{context.Project.Name}: {string.Join("; ", result.Changes)}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);
        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var collector = await HmiErrorCollector.StartAsync(session, cancellationToken);
        var watched = HmiAuthoringTools.WatchedFiles(directory);
        var packagesConfig = Path.Combine(directory, "packages.config");
        watched["packages.config"] = File.Exists(packagesConfig) ? HmiFileText.Read(packagesConfig).Sha256 : null;
        var xaePid = await session.GetXaeProcessIdAsync(cancellationToken);
        (bool Ok, string? LastError) call;
        try
        {
            result.MayHaveApplied = true;
            call = verb == "remove"
                ? await session.RemoveHmiNuGetPackageAsync(directory, id, cancellationToken)
                : await session.AddHmiNuGetPackageAsync(directory, chosenSource!, id, version!, cancellationToken);
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
        if (call.LastError is { } lastError)
            result.Warnings.Add("TE2000 reported: " + lastError);

        // After the call returns the IDE keeps working (restore, schemas, server restart) and may still raise a prompt
        // (licence, reload): the waits watch for one and report it as Blocked.
        bool verified;
        HmiEngineeringServer? server = null;
        try
        {
            verified = await WaitWatchingAsync(() =>
            {
                var now = HmiPackages.Read(directory).Find(id);
                return verb == "remove" ? now is null : now is not null && HmiPackageInventory.Compare(now.Version, version!) == 0;
            }, TimeSpan.FromSeconds(60), xaePid, cancellationToken);
            // The IDE restarts the engineering server after a package change; wait until this XAE's server listens again.
            await WaitWatchingAsync(() =>
            {
                server = HmiEngineeringServerLocator.FindRecent(directory, TimeSpan.FromMinutes(5))
                    .FirstOrDefault(s => !s.Stale && s.Listening && (xaePid is null || s.ParentProcessId == xaePid));
                return server is not null;
            }, TimeSpan.FromSeconds(120), xaePid, cancellationToken);
            await SettleAsync(session, xaePid, cancellationToken);
        }
        catch (HmiIdeBlockedException blocked)
        {
            HmiControlCatalog.Invalidate(directory);
            return result.Block(blocked, mayHaveApplied: true);
        }
        var dropped = HmiControlCatalog.Invalidate(directory);
        var now = HmiPackages.Read(directory).Find(id);
        result.Registry = new
        {
            CallResult = call.Ok,
            PackagesConfig = now is null ? $"{id} not listed" : $"{now.Id} {now.Version}{(now.Restored ? " (restored)" : " (NOT restored)")}",
            Verified = verified,
            Server = server is null ? "the engineering server is not listening again yet (check get_hmi_project)" : $"listening on {server.Endpoint}",
            CatalogCache = dropped ? "dropped" : "not cached",
        };
        if (!verified)
            result.Warnings.Add("packages.config does not show the change yet; check the 'TwinCAT HMI' output in XAE and run manage_hmi_packages action=list.");
        foreach (var side in HmiAuthoringTools.SideEffects(directory, watched))
            result.Files.Add(side);
        result.Notes.Add("The server configuration under Server/ may also change (virtual directories); it is not shown.");
        result.Applied = call.Ok && verified;
        result.MayHaveApplied = result.Applied ? null : true;
        if (!result.Applied)
            result.Reason = $"TE2000 {(call.Ok ? "accepted" : "rejected")} the package change{(verified ? "" : " and packages.config does not show it")}.";
        result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();
    }

    private static bool IsLocalSource(string source) => !Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.IsFile || uri.IsUnc;

    private static bool SameSource(string a, string b)
    {
        if (string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
            return true;
        try { return IsLocalSource(a) && IsLocalSource(b) && HmiPathIdentity.Same(a, b); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    // --- map_hmi_symbol -------------------------------------------------------------------------------------

    [McpServerTool(Name = "map_hmi_symbol"), Description(
        "Maps a PLC symbol into the TwinCAT HMI server through the attached XAE (TE2000's ITcHmiServer.MapSymbol), so pages can bind it with " +
        "%s%<mapName>%/s%, then verifies it with GetMappedSymbols. Only a mapping: no value is written to the PLC, and the preview write guard " +
        "stays on. Refused when an ADS runtime of the HMI server is on Safety:BlockedNetIds, for symbols that are already mapped, and in any mode " +
        "but Ide (the server configuration under Server/ is never written by the MCP; the IDE writes it). Use list_hmi_symbols source=unmapped " +
        "to find the name (the TMC path, e.g. 'PLC1.MAIN.bStart'). Runs as a dry run by default; mapping changes the server configuration, so " +
        "ask the user before running it with dryRun=false.")]
    public static async Task<string> MapHmiSymbol(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("The server symbol name pages will bind, e.g. 'PLC1.MAIN.bStart'.")] string mapName,
        [Description("The extension's address of the symbol. For ADS, omit to derive it from mapName ('PLC1.MAIN.bStart' -> 'PLC1::MAIN::bStart').")] string? internalName = null,
        [Description("The server extension that serves the symbol (default 'ADS').")] string domain = "ADS",
        [Description("true (default): check and show the mapping, change nothing.")] bool dryRun = true,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var target = HmiAuthoringTools.Target(context);
        if (IdeOnlyRefusal(session, safety, target, "Mapping a symbol") is { } refusal)
            return result.Refuse(refusal);
        mapName = mapName.Trim();
        domain = string.IsNullOrWhiteSpace(domain) ? "ADS" : domain.Trim();
        if (!Regex.IsMatch(mapName, @"^[A-Za-z_][\w.\[\]:]*$") || mapName.Contains("%", StringComparison.Ordinal))
            return result.Refuse($"'{mapName}' is not a symbol name: use the dotted PLC path, e.g. 'PLC1.MAIN.bStart'.");
        var directory = context.Project.Directory;
        var isAds = domain.Equals("ADS", StringComparison.OrdinalIgnoreCase);
        var internalAddress = internalName?.Trim() is { Length: > 0 } given ? given : isAds ? AdsAddress(mapName) : mapName;

        // Which PLC the server would read: the ADS runtimes of its configuration (read through the secrets filter).
        var serverConfig = HmiServerConfigReader.Read(directory);
        var adsEnabled = serverConfig.Extensions.FirstOrDefault(e => e.Name.Equals("TcHmiAds", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("ADS", StringComparison.OrdinalIgnoreCase))?.Enabled != false;
        var runtimes = serverConfig.AdsRuntimes.Where(r => r.Enabled != false).ToList();
        string? runtimeName = null;
        if (isAds)
        {
            runtimeName = internalAddress.Contains("::", StringComparison.Ordinal) ? internalAddress.Split("::")[0] : internalAddress.Split('.')[0];
            var runtime = runtimes.FirstOrDefault(r => r.Name.Equals(runtimeName, StringComparison.OrdinalIgnoreCase));
            if (runtime is null)
                return result.Refuse($"'{runtimeName}' is not an enabled ADS runtime of the HMI server (runtimes: {(runtimes.Count == 0 ? "none" : string.Join(", ", runtimes.Select(r => r.Name)))}).");
            if (!adsEnabled)
                result.Warnings.Add("The ADS extension of the HMI server is disabled: the symbol is mapped but has no value until it is enabled.");
            if (runtime.ReadOnly == true)
                result.Notes.Add($"The ADS runtime '{runtime.Name}' is READ_ONLY: the server reads the symbol but never writes it.");
        }
        var safetyDecision = safety.CheckHmiServerTargets(runtimes.Select(r => r.NetId), "HmiMapSymbol", $"{context.Project.Name}: {mapName}");
        if (!safetyDecision.IsAllowed)
            return result.Refuse(safetyDecision.Reason);

        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var mappedOnDisk = HmiMappedSymbols.Read(directory);
        if (mappedOnDisk.FirstOrDefault(s => s.Name.Equals(mapName, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            result.Registry = new { existing.Name, existing.Domain, existing.Mapping, Binding = $"%s%{existing.Name}%/s%" };
            return result.Refuse($"'{existing.Name}' is already mapped (domain {existing.Domain}); bind it with %s%{existing.Name}%/s%.");
        }
        IReadOnlyList<HmiIdeMappedSymbol> ideMapped;
        try { ideMapped = await session.GetHmiMappedSymbolsAsync(directory, refresh: false, cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        if (ideMapped.FirstOrDefault(s => s.MappedName.Equals(mapName, StringComparison.OrdinalIgnoreCase)) is { } known)
            return result.Refuse($"'{known.MappedName}' is already mapped in the server (domain {known.Domain}); bind it with %s%{known.MappedName}%/s%.");
        var entry = workspace.AllSymbols.Get(mapName);
        if (isAds && entry is null)
            result.Warnings.Add($"'{mapName}' is not in the project's TMC files; check the name with list_hmi_symbols source=unmapped. The server maps only symbols the PLC runtime has.");

        result.Changes.Add($"map {mapName} -> {domain}:{internalAddress}{(entry?.Type is { } type ? $" ({type})" : "")}");
        result.Registry = new { Binding = $"%s%{mapName}%/s%", Domain = domain, InternalName = internalAddress, Runtime = runtimeName, PlcType = entry?.Type };
        if (HmiSymbolGrants.GroupsGranting(directory, mapName) is { Count: > 0 } strayGroups)
            result.Notes.Add($"The server configuration already has an access entry for '{mapName}' in user group(s) {string.Join(", ", strayGroups)} although it is not mapped (an earlier mapping attempt that failed leaves one).");
        if (dryRun)
        {
            result.DryRun = true;
            result.Notes.Add("Dry run: nothing was mapped. Ask the user before mapping (it changes the HMI server configuration).");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiMapSymbol", $"{context.Project.Name}: {mapName} -> {domain}:{internalAddress}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);
        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var collector = await HmiErrorCollector.StartAsync(session, cancellationToken);
        (bool Ok, string? LastError, IReadOnlyList<HmiIdeMappedSymbol> Mapped) mapped;
        try
        {
            result.MayHaveApplied = true;
            mapped = await session.MapHmiSymbolAsync(directory, mapName, internalAddress, domain, cancellationToken);
        }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
        if (mapped.LastError is { } lastError)
            result.Warnings.Add("TE2000 reported: " + lastError);
        var listed = mapped.Mapped.FirstOrDefault(s => s.MappedName.Equals(mapName, StringComparison.OrdinalIgnoreCase));
        HmiMappedSymbol? onDisk = null;
        await HmiAuthoringTools.WaitForAsync(() =>
        {
            onDisk = HmiMappedSymbols.Read(directory).FirstOrDefault(s => s.Name.Equals(mapName, StringComparison.OrdinalIgnoreCase));
            return onDisk is not null;
        }, TimeSpan.FromSeconds(10), cancellationToken);
        result.Registry = new
        {
            Binding = $"%s%{mapName}%/s%",
            CallResult = mapped.Ok,
            Server = listed is null ? "NOT listed by GetMappedSymbols" : $"mapped ({listed.Domain}{(listed.Type is { } t ? ", " + t : "")}{(listed.ReadOnly ? ", read-only" : "")})",
            ServerConfig = onDisk is null ? "not in the server configuration on disk yet (the IDE writes it on save)" : $"listed: {onDisk.Mapping}",
        };
        result.Applied = listed is not null;
        result.MayHaveApplied = result.Applied ? null : true;
        if (!result.Applied)
        {
            result.Reason = $"TE2000 {(mapped.Ok ? "accepted" : "rejected")} the mapping but the server does not list '{mapName}'. Check the name (list_hmi_symbols source=unmapped) and internalName, and that the ADS runtime is reachable: the server resolves the symbol from the running PLC (IdeErrors shows a runtime that timed out).";
            result.Warnings.Add($"TE2000 can still add an access entry for '{mapName}' to the __SystemUsers user group (USERGROUPS/__SystemUsers/SYMBOLS of TcHmiSrv.Config.default.json) although nothing was mapped; the IDE writes it on the next project save. It grants nothing while the symbol is unmapped; remove it in the server's permission management if the symbol will not be mapped.");
        }
        else
            result.Notes.Add($"Bind it with %s%{mapName}%/s%. A preview shows its live value only in a runtime look; the designer look shows layout.");
        result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();
    }

    /// <summary>"PLC1::MAIN::fbMotor::bRun" for "PLC1.MAIN.fbMotor.bRun": the ADS extension's address of a PLC symbol (indices kept).</summary>
    internal static string AdsAddress(string mapName)
    {
        if (mapName.Contains("::", StringComparison.Ordinal))
            return mapName;
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < mapName.Length; i++)
        {
            switch (mapName[i])
            {
                case '[': depth++; break;
                case ']': depth--; break;
                case '.' when depth == 0:
                    parts.Add(mapName[start..i]);
                    start = i + 1;
                    break;
            }
        }
        parts.Add(mapName[start..]);
        return string.Join("::", parts);
    }

    // --- helpers --------------------------------------------------------------------------------------------

    /// <summary>
    /// Waits (up to 20 s) until the IDE answers DTE calls again: right after a build or a package change XAE rejects
    /// them for a while (RPC_E_CALL_REJECTED), and the Error List delta read then would be incomplete.
    /// </summary>
    private static async Task SettleAsync(XaeShellSession session, int? xaePid, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            ThrowIfDialog(xaePid);
            HmiIdeMessages messages;
            try { messages = await session.ReadIdeMessagesAsync(ct); }
            catch (HmiIdeBlockedException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ThrowIfDialog(xaePid);
                return;
            }
            if (messages.Problems.Count == 0 || messages.Problems.Any(p => p.Contains("dialog", StringComparison.OrdinalIgnoreCase) || p.Contains("No XAE", StringComparison.Ordinal)))
                return;
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>
    /// <see cref="HmiAuthoringTools.WaitForAsync"/> that also watches the XAE for a modal dialog: the IDE keeps
    /// working after a TE2000 call returns and can raise a prompt then, which the call's own watchdog never sees.
    /// Throws <see cref="HmiIdeBlockedException"/> naming the dialog (never answers it).
    /// </summary>
    internal static async Task<bool> WaitWatchingAsync(Func<bool> condition, TimeSpan timeout, int? xaePid, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (condition())
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            ThrowIfDialog(xaePid);
            if (watch.Elapsed > timeout)
                return false;
            await Task.Delay(500, ct);
        }
    }

    private static void ThrowIfDialog(int? xaePid)
    {
        if (xaePid is > 0 && HmiIdeGuard.FindModalDialogs(xaePid.Value) is { Count: > 0 } dialogs)
            throw new HmiIdeBlockedException(xaePid.Value, dialogs);
    }

    private static string Refused(Result result, object registry, string reason)
    {
        result.Registry = registry;
        return result.Refuse(reason);
    }

    /// <summary>Why the target cannot be changed in its mode (IdeElsewhere, IdeShared, Files), as the authoring tools say it; null in Ide mode.</summary>
    private static string? Refusal(XaeShellSession session, SafetyGate safety, HmiWriteTarget target, bool files = false)
    {
        if (HmiAuthoringTools.Coordinator(session, safety, files).Refusal(target) is { } refusal)
            return refusal;
        return ItemHosts(session).ContainsKey(target.Mode) ? null : $"{target.ProjectName} cannot be changed in {target.Mode} mode.";
    }

    /// <summary>For the tools TE2000 alone can do (build, packages, symbol mapping): Files mode says so; other modes as <see cref="Refusal"/>.</summary>
    private static string? IdeOnlyRefusal(XaeShellSession session, SafetyGate safety, HmiWriteTarget target, string what, string extra = "")
        => target.Mode == HmiWriteMode.Files
            ? $"{what} needs TE2000, and no XAE has {target.ProjectName} open (Files mode has no IDE to do it){extra}. Attach to an XAE that has the " +
              "solution open (attach_xae_shell), or open it with open_xae_project (ask the user first: that starts an engineering server that connects to the PLC)."
            : Refusal(session, safety, target);

    private static string Describe(HmiReference r)
        => $"{r.Page}{(r.Line > 0 ? ":" + r.Line : "")}{(r.ControlId is { } id ? " " + id : "")} {r.Where}: {r.Text}";

    private static IReadOnlyList<T>? NullIfEmpty<T>(IReadOnlyList<T> list) => list.Count > 0 ? list : null;
}
