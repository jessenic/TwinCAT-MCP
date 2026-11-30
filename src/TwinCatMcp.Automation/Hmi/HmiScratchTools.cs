using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scratch;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// TwinCAT HMI scratch servers, applying scratch work back, and package restore without the IDE (Phase 6). A scratch
/// copy is a private copy of an HMI project under %LOCALAPPDATA%\TwinCatMcp\hmi-scratch\&lt;id&gt; with its own
/// engineering server on free loopback ports and the ADS runtimes disabled (noPlc) or read-only: pages can be created,
/// edited and rendered there in Files mode (project='scratch:&lt;id&gt;') without an IDE and without a PLC, then applied
/// back to the real project through its own mode. Everything here is audited through <see cref="SafetyGate"/>.
/// </summary>
[McpServerToolType]
public static class HmiScratchTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ProjectDescription =
        "HMI project to copy: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE.";

    // --- start_hmi_scratch_server -------------------------------------------------------------------------------

    [McpServerTool(Name = "start_hmi_scratch_server"), Description(
        "Copies a TwinCAT HMI project to a private scratch folder (%LOCALAPPDATA%\\TwinCatMcp\\hmi-scratch\\<id>) and starts its own engineering " +
        "server (the project's TcHmiSrv package, as XAE starts it) on free loopback ports, with no IDE. The copy leaves out tchmipublish.config.json " +
        "and every TcHmiUserManagement.*.json, copies only the restored package versions packages.config pins (read-only), sets every ADS " +
        "runtime READ_ONLY and, with noPlc=true (default), disabled, and disables the event logger's target systems; extension configs that still " +
        "hold a device address are named in Copy.Ads.Notes. The original project is only read. " +
        "Then use project='scratch:<id>' with create_hmi_item, edit_hmi_page, write_hmi_file (Files mode) and screenshot_hmi_page (runtime look by " +
        "default), bring the result back with apply_hmi_scratch_changes, and always end with stop_hmi_scratch_server. noPlc=false lets the scratch " +
        "server read the configured PLC (read-only): ask the user before using it. Takes 10 to 60 s (the copy includes the packages). A TcHmiSrv " +
        "that no XAE started runs as a runtime server and needs a TF2000 server license (or an active trial) on the machine; without one it " +
        "answers HTTP 460 and the result says LicenseRequired: the copy is kept (Files mode works on it), and its .scratch.sln can be opened with " +
        "open_xae_project (ask the user) to render it through the IDE's own engineering server.")]
    public static async Task<string> StartHmiScratchServer(PlcProjectIndex index, XaeShellSession session, SafetyGate safety, HmiScratchServers servers,
        [Description(ProjectDescription)] string? project = null,
        [Description("Id for the copy (letters, digits, '-', '_'); a new one when omitted.")] string? id = null,
        [Description("true (default): disable every ADS runtime in the copy, so no PLC is contacted. false: keep them, read-only (ask the user first).")] bool noPlc = true,
        [Description("true (default): start the scratch server. false: only make the copy (for Files-mode work and CI, or to open its .scratch.sln in an XAE this MCP launches).")] bool server = true,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var store = servers.Store;
        if (store.FindByProjectDirectory(context.Project.Directory) is { } already)
            return Serialize(new { Started = false, Reason = $"{context.Project.Name} is itself scratch copy '{already.Id}'; start a scratch server from the original project." });
        var scratchId = id is null ? HmiScratchStore.NewId() : HmiScratchStore.ValidateId(id);
        if (store.Load(scratchId) is not null || Directory.Exists(store.CopyRootOf(scratchId)))
            return Serialize(new { Started = false, Reason = $"Scratch id '{scratchId}' is taken; choose another id or stop_hmi_scratch_server it first." });
        if (!noPlc)
        {
            var config = HmiServerConfigReader.Read(context.Project.Directory);
            var preview = safety.CheckHmiPreview(config.AdsRuntimes.Where(r => r.Enabled != false).Select(r => r.NetId), false, $"{context.Project.Name} scratch (noPlc=false)");
            if (!preview.IsAllowed)
                return Serialize(new { Started = false, Reason = preview.Reason });
        }
        var audit = safety.CheckAutomationOperation("HmiScratch", $"start {scratchId} from {context.Project.HmiprojPath} (noPlc={noPlc})");
        if (!audit.IsAllowed)
            return Serialize(new { Started = false, Reason = audit.Reason });

        var watch = Stopwatch.StartNew();
        HmiScratchManifest manifest;
        HmiScratchAdsEdit ads;
        try
        {
            (manifest, ads) = await Task.Run(() =>
            {
                var m = HmiScratchCopier.Copy(store, scratchId, context.Project.HmiprojPath, noPlc, out var a, cancellationToken);
                return (m, a);
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or FormatException)
        {
            var cleaned = TryDelete(store, scratchId);
            return Serialize(new { Started = false, Reason = $"The copy failed: {ex.Message}", CopyRemoved = cleaned });
        }
        var copyMs = watch.ElapsedMilliseconds;
        var copy = new
        {
            Id = scratchId,
            Project = HmiScratchStore.ProjectPrefix + scratchId,
            CopyDirectory = manifest.ProjectDirectory,
            Solution = manifest.SolutionPath,
            Original = manifest.OriginalHmiprojPath,
            manifest.Packages,
            Files = manifest.Baseline.Count,
            Ads = new { ads.ConfigUrl, ads.Runtimes, ReadOnly = true, Disabled = ads.Disabled, ads.DisabledTargets, Notes = ads.Notes.Count > 0 ? ads.Notes : null },
            LeftOut = HmiScratchCopier.ExcludedFileNames,
        };
        if (!server)
            return Serialize(new
            {
                Started = false,
                Copied = true,
                Copy = copy,
                TimingMs = new { Copy = copyMs },
                Next = $"Work on it with project='scratch:{scratchId}' (Files mode). To render it, open {manifest.SolutionPath} with open_xae_project " +
                       "(an XAE this MCP launches; ask the user first) and use screenshot_hmi_page there, or start_hmi_scratch_server on a machine with a " +
                       "TF2000 license. stop_hmi_scratch_server deletes the copy.",
            });

        HmiScratchServerInfo started;
        try
        {
            started = await servers.StartAsync(manifest, TimeSpan.FromSeconds(90), cancellationToken);
        }
        catch (HmiScratchLicenseException license)
        {
            // The copy itself is fine: keep it for Files-mode work or an owned XAE, and say how to get rid of it.
            return Serialize(new
            {
                Started = false,
                Copied = true,
                LicenseRequired = true,
                Reason = license.Message,
                StoppedServer = new { license.Endpoint, license.ProcessId },
                Copy = copy,
                Next = $"Ask the user whether to activate a TF2000 (trial) license on this machine, or open {manifest.SolutionPath} with open_xae_project " +
                       $"(an XAE this MCP launches; its engineering server is licensed through the IDE) and render with project='scratch:{scratchId}'. " +
                       $"Files-mode edits work as they are. stop_hmi_scratch_server id='{scratchId}' deletes the copy.",
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            var cleaned = TryDelete(store, scratchId);
            return Serialize(new { Started = false, Reason = $"The scratch server did not start: {ex.Message}", CopyRemoved = cleaned });
        }

        return Serialize(new
        {
            Started = true,
            started.Endpoint,
            started.ProcessId,
            Warning = started.InJob ? null : $"Windows refused the kill-on-close job, so the scratch server (process {started.ProcessId}) would outlive a crash of this MCP; always end with stop_hmi_scratch_server.",
            Copy = copy,
            TimingMs = new { Copy = copyMs, Total = watch.ElapsedMilliseconds },
            Next = "Use project='scratch:" + scratchId + "' with create_hmi_item, edit_hmi_page, write_hmi_file and screenshot_hmi_page. " +
                   "apply_hmi_scratch_changes brings verified edits back (dryRun first); stop_hmi_scratch_server ends the server and deletes the copy.",
        });
    }

    // --- stop_hmi_scratch_server --------------------------------------------------------------------------------

    [McpServerTool(Name = "stop_hmi_scratch_server"), Description(
        "Stops the engineering server start_hmi_scratch_server started for a scratch copy (only that process and what it started, by the PID this " +
        "MCP recorded) and deletes the copy. When deleteCopy is omitted, a copy that still differs from the original (changes not applied with " +
        "apply_hmi_scratch_changes) is kept and its PendingChanges are listed: show them to the user and ask before deleting with deleteCopy=true, " +
        "which discards that work. deleteCopy=false keeps the copy. Returns the stopped PIDs and confirms that no server serves the copy and " +
        "whether the folder is gone.")]
    public static async Task<string> StopHmiScratchServer(HmiScratchServers servers, SafetyGate safety,
        [Description("The scratch id from start_hmi_scratch_server.")] string id,
        [Description("true: delete the copy even when it holds unapplied changes (ask the user first). false: keep it. Omitted: delete only a copy without pending changes.")] bool? deleteCopy = null,
        CancellationToken cancellationToken = default)
    {
        var store = servers.Store;
        id = HmiScratchStore.ValidateId(id);
        var manifest = store.Load(id);
        if (manifest is null)
        {
            var known = string.Join(", ", store.List().Select(m => m.Id));
            return Serialize(new { Stopped = false, Reason = $"No scratch copy '{id}'. Known: {(known.Length > 0 ? known : "none")}." });
        }
        safety.CheckAutomationOperation("HmiScratch", $"stop {id} (deleteCopy={deleteCopy})");

        var stopped = (await servers.StopAsync(id, cancellationToken)).ToList();
        var notes = new List<string>();
        // A server recorded by an earlier run of this MCP: its job object ended it when that MCP exited. If the
        // recorded process is still there, it is stopped only when it is provably that server and its MCP is gone.
        if (stopped.Count == 0 && manifest.ServerProcessId is { } recorded && TryGetProcess(recorded) is { } process)
        {
            using (process)
            {
                if (IsRecordedServer(process, manifest))
                {
                    if (manifest.OwnerProcessId is { } owner && owner != Environment.ProcessId && TryGetProcess(owner) is { } ownerProcess)
                    {
                        ownerProcess.Dispose();
                        return Serialize(new { Stopped = false, Reason = $"The scratch server (process {recorded}) belongs to another running MCP server (process {owner}); stop it from there." });
                    }
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(cancellationToken);
                    stopped.Add(recorded);
                }
                else
                {
                    notes.Add($"Process {recorded} is no longer the recorded scratch server (another program reuses the id); it was left alone.");
                }
            }
        }

        var remaining = HmiEngineeringServerLocator.Find(manifest.ProjectDirectory).Select(s => s.ProcessId).ToList();
        IReadOnlyList<string>? pending = null;
        try
        {
            // A change the original already has (applied with apply_hmi_scratch_changes) is no unapplied work.
            pending = HmiScratchDiff.Compute(manifest).Where(c => !c.InOriginal).Select(c => $"{c.Url} ({c.Kind.ToString().ToLowerInvariant()})").ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"The copy could not be compared with its baseline ({ex.Message}).");
        }
        var delete = deleteCopy ?? pending is { Count: 0 };
        if (deleteCopy is null && !delete)
            notes.Add(pending is null
                ? "The copy was kept: whether it holds unapplied work could not be checked. Ask the user, then delete it with deleteCopy=true."
                : "The copy was kept because it holds changes that were not applied (PendingChanges). Show them to the user: apply them with " +
                  "apply_hmi_scratch_changes, or delete the copy with deleteCopy=true only after the user agrees to discard them.");
        var holders = HmiXaeHolders.Find(manifest.SolutionPath, manifest.ProjectDirectory);
        var deleted = false;
        if (delete)
        {
            if (remaining.Count > 0)
                notes.Add($"The copy was not deleted: TcHmiSrv process {string.Join(", ", remaining)} still serves it (not started by this MCP, so it is not stopped).");
            else if (holders.Count > 0)
                notes.Add($"The copy was not deleted: {HmiXaeHolders.Describe(holders)} has it open. Close it there first (disconnect_xae_shell terminate=true for an XAE this MCP launched).");
            else
                deleted = TryDelete(store, id);
        }
        return Serialize(new
        {
            Stopped = true,
            Id = id,
            StoppedProcessIds = stopped,
            ServersStillServingCopy = remaining.Count > 0 ? remaining : null,
            OpenIn = holders.Count > 0 ? holders.Select(h => h.ProcessId) : null,
            PendingChanges = pending is { Count: > 0 } ? pending : null,
            CopyDeleted = delete ? deleted : (bool?)null,
            CopyExists = Directory.Exists(manifest.CopyRoot),
            Notes = notes.Count > 0 ? notes : null,
        });
    }

    // --- apply_hmi_scratch_changes ------------------------------------------------------------------------------

    [McpServerTool(Name = "apply_hmi_scratch_changes"), Description(
        "Brings changes made in a scratch copy back into the original TwinCAT HMI project, through the original's own mode: new views, contents and " +
        "user controls with create_hmi_item (then their markup with write_hmi_file), changed pages, scripts, styles and .usercontrol.json/" +
        ".function.json with write_hmi_file against the hash they had when the copy was made, and startupView/activeTheme/loginPage with " +
        "set_hmi_project_config. Refuses everything when an original file changed since the copy was made (Conflicts). Server/** and generated files " +
        "are never applied; deletions and other new files are listed as Skipped. dryRun=true (default) lists the plan: show it to the user and apply " +
        "with dryRun=false only after they agree. The original must be open in the attached XAE (Ide mode) or, with ideMode='files', in no IDE.")]
    public static async Task<string> ApplyHmiScratchChanges(PlcProjectIndex index, XaeShellSession session, SafetyGate safety, HmiScratchServers servers,
        [Description("The scratch id from start_hmi_scratch_server.")] string id,
        [Description("Project-relative paths to apply (a page brings its .usercontrol.json along); all changes when omitted.")] string[]? paths = null,
        [Description("true (default): list what would be applied. false: apply.")] bool dryRun = true,
        [Description("'files' applies to an original no IDE has open (Files mode; ask the user first). Omit to apply through the attached XAE.")] string? ideMode = null,
        CancellationToken cancellationToken = default)
        => await ApplyAsync(index, session, safety, servers.Store, id, paths, dryRun, ideMode, cancellationToken);

    internal static async Task<string> ApplyAsync(PlcProjectIndex index, XaeShellSession session, SafetyGate safety, HmiScratchStore store,
        string id, string[]? paths, bool dryRun, string? ideMode, CancellationToken ct)
    {
        id = HmiScratchStore.ValidateId(id);
        var manifest = store.Load(id) ?? throw new ArgumentException($"No scratch copy '{id}'.");
        var plan = HmiScratchApplyPlan.Build(manifest, paths);
        if (!dryRun && plan.Conflicts.Count > 0)
            return Serialize(new { Applied = false, DryRun = (bool?)null, Id = id, Reason = "The original changed since the copy was made; nothing was applied. Start a new scratch copy from the current original and redo the work there.", plan.Conflicts, plan.Skipped });
        if (dryRun || plan.Actions.Count == 0)
        {
            return Serialize(new
            {
                Applied = false,
                DryRun = dryRun ? true : (bool?)null,
                Id = id,
                Original = manifest.OriginalHmiprojPath,
                Actions = plan.Actions.Select(a => new { a.Kind, a.Path, a.Detail }),
                Conflicts = plan.Conflicts.Count > 0 ? plan.Conflicts : null,
                Skipped = plan.Skipped.Count > 0 ? plan.Skipped : null,
                Reason = plan.Actions.Count == 0 ? "Nothing to apply." : null,
                Notes = dryRun ? new[] { "Dry run: nothing was written. Show this plan to the user; run with dryRun=false to apply." } : null,
            });
        }

        safety.CheckAutomationOperation("HmiScratch", $"apply {id} to {manifest.OriginalHmiprojPath}: {plan.Actions.Count} change(s)");
        var project = manifest.OriginalHmiprojPath;
        var results = new List<object>();
        var failed = false;
        foreach (var action in plan.Actions)
        {
            if (failed)
            {
                results.Add(new { action.Kind, action.Path, Applied = false, Reason = "Not attempted: an earlier change failed." });
                continue;
            }
            safety.CheckAutomationOperation("HmiScratch", $"apply {id}: {action.Kind} {action.Path}");
            try
            {
                failed |= !await ApplyActionAsync(action);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Earlier actions are already in the original: report them with this failure instead of losing the report.
                results.Add(new { action.Kind, action.Path, Applied = false, MayHaveApplied = true, Reason = $"{ex.GetType().Name}: {ex.Message}" });
                failed = true;
            }
        }
        return Serialize(new
        {
            Applied = !failed,
            Id = id,
            Original = manifest.OriginalHmiprojPath,
            Results = results,
            Skipped = plan.Skipped.Count > 0 ? plan.Skipped : null,
            Notes = new[]
            {
                failed
                    ? "Not everything was applied: the Results list what is in the original now. Check it with validate_hmi_project before retrying."
                    : "Check the original with validate_hmi_project; the scratch copy is unchanged (stop_hmi_scratch_server deletes it).",
            },
        });

        async Task<bool> ApplyActionAsync(HmiScratchAction action)
        {
            JsonElement outcome;
            var ok = true;
            switch (action.Kind)
            {
                case "create":
                {
                    outcome = Parse(await HmiAuthoringTools.CreateHmiItem(index, session, safety, action.ItemKind!, action.Path[..^Path.GetExtension(action.Path).Length],
                        ideMode: ideMode, project: project, cancellationToken: ct));
                    results.Add(new { action.Kind, action.Path, Applied = Applied(outcome), Reason = Reason(outcome) });
                    if (!Applied(outcome))
                    {
                        ok = false;
                        break;
                    }
                    foreach (var file in new[] { action.Path }.Concat(action.Dependents))
                    {
                        var copyText = File.ReadAllText(HmiPaths.FullPath(manifest.ProjectDirectory, file));
                        var originalPath = HmiPaths.FullPath(manifest.OriginalProjectDirectory, file);
                        if (!File.Exists(originalPath))
                            continue;
                        var created = HmiFileText.Read(originalPath);
                        if (created.Text == copyText)
                            continue;
                        var write = Parse(await HmiAuthoringTools.WriteHmiFile(index, session, safety, file, copyText, created.Sha256, validate: "warn",
                            ideMode: ideMode, project: project, cancellationToken: ct));
                        results.Add(new { Kind = "write", Path = file, Applied = Applied(write), Reason = Reason(write) });
                        ok &= Applied(write);
                    }
                    break;
                }
                case "write":
                {
                    var copyText = File.ReadAllText(HmiPaths.FullPath(manifest.ProjectDirectory, action.Path));
                    outcome = Parse(await HmiAuthoringTools.WriteHmiFile(index, session, safety, action.Path, copyText, action.ExpectedHash!, validate: "warn",
                        ideMode: ideMode, project: project, cancellationToken: ct));
                    results.Add(new { action.Kind, action.Path, Applied = Applied(outcome), Reason = Reason(outcome) });
                    ok &= Applied(outcome);
                    break;
                }
                case "config":
                {
                    var values = action.Settings!;
                    outcome = Parse(await HmiAuthoringTools.SetHmiProjectConfig(index, session, safety,
                        startupView: values.GetValueOrDefault("startupView"), theme: values.GetValueOrDefault("activeTheme"),
                        loginPage: values.GetValueOrDefault("loginPage"), ideMode: ideMode, project: project, cancellationToken: ct));
                    results.Add(new { action.Kind, action.Path, Applied = Applied(outcome), Reason = Reason(outcome) });
                    ok &= Applied(outcome);
                    break;
                }
            }
            return ok;
        }
    }

    // --- restore_hmi_packages -----------------------------------------------------------------------------------

    [McpServerTool(Name = "restore_hmi_packages"), Description(
        "Restores the NuGet packages a TwinCAT HMI project's packages.config pins into the solution's Packages folder without the IDE (Files mode, " +
        "CI, fresh clones): runs an existing nuget.exe (nugetPath, else TWINCAT_MCP_NUGET, else the one TE2000 installs, else PATH; never downloaded) " +
        "with 'restore <packages.config> -PackagesDirectory <Packages> -Source <folder> -NonInteractive'. Sources must be local or UNC folders " +
        "(default: the Beckhoff offline feed %ProgramData%\\Beckhoff\\NuGetPackages), so nothing is fetched from the internet. Refused while an " +
        "IDE or engineering server holds the project (XAE restores on load). dryRun=true (default) shows the command and the missing packages.")]
    public static async Task<string> RestoreHmiPackages(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Path to nuget.exe; found automatically when omitted.")] string? nugetPath = null,
        [Description("Package source folders (local or UNC); default the Beckhoff offline feed.")] string[]? sources = null,
        [Description("true (default): show the command only.")] bool dryRun = true,
        [Description("HMI project: a .sln, .hmiproj or folder path, the HMI project name, or 'scratch:<id>'.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        if (context.Mode != HmiTools.HmiMode.Files)
            return Serialize(new { Applied = false, context.Mode, Reason = $"{context.Project.Name} is open in XAE, which restores its packages itself; restore_hmi_packages is for projects no IDE has open." });
        if (HmiFilesModeGuard.Refusal(context.Project.Name, HmiEngineeringServerLocator.Find(context.Project.Directory), null) is { } held)
            return Serialize(new { Applied = false, context.Mode, Reason = held });
        if (HmiAuthoringTools.HeldByIde(context.Project.Name, null, context.Project.Directory) is { } open)
            return Serialize(new { Applied = false, context.Mode, Reason = open });
        HmiNuGetRestorePlan plan;
        try { plan = HmiNuGetRestore.Plan(context.Project.Directory, nugetPath, sources); }
        catch (InvalidOperationException ex) { return Serialize(new { Applied = false, context.Mode, Reason = ex.Message }); }
        var command = new { NuGet = plan.NuGetPath, FoundBy = plan.NuGetSource, plan.Arguments, plan.Sources, Missing = plan.Missing };
        if (dryRun || plan.Missing.Count == 0)
            return Serialize(new
            {
                Applied = false,
                DryRun = dryRun ? true : (bool?)null,
                context.Mode,
                Command = command,
                Reason = plan.Missing.Count == 0 ? "Every package packages.config pins is restored already." : null,
            });
        var audit = safety.CheckAutomationOperation("HmiPackage", $"restore {plan.PackagesConfig} from {string.Join(";", plan.Sources)}");
        if (!audit.IsAllowed)
            return Serialize(new { Applied = false, Reason = audit.Reason });
        var outcome = await HmiNuGetRestore.RunAsync(plan, context.Project.Directory, TimeSpan.FromMinutes(10), cancellationToken);
        return Serialize(new
        {
            Applied = outcome.ExitCode == 0 && outcome.StillMissing.Count == 0,
            context.Mode,
            Command = command,
            outcome.ExitCode,
            StillMissing = outcome.StillMissing.Count > 0 ? outcome.StillMissing : null,
            Output = outcome.Output,
        });
    }

    // --- helpers ------------------------------------------------------------------------------------------------

    private static bool TryDelete(HmiScratchStore store, string id)
    {
        try
        {
            if (store.Load(id) is null)
                return !Directory.Exists(store.CopyRootOf(id));
            store.Delete(id);
            return !Directory.Exists(store.CopyRootOf(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return false;
        }
    }

    private static Process? TryGetProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The process is the server the manifest recorded: TcHmiSrv from the copy's own package, started then.</summary>
    private static bool IsRecordedServer(Process process, HmiScratchManifest manifest)
    {
        try
        {
            var path = process.MainModule?.FileName;
            var startedUtc = process.StartTime.ToUniversalTime();
            return path is not null
                   && Path.GetFullPath(path).StartsWith(Path.GetFullPath(manifest.CopyRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   && manifest.ServerStartedUtc is { } recorded && Math.Abs((startedUtc - recorded).TotalSeconds) < 10;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static bool Applied(JsonElement result) => result.TryGetProperty("Applied", out var a) && a.ValueKind == JsonValueKind.True;

    private static string? Reason(JsonElement result) => result.TryGetProperty("Reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
