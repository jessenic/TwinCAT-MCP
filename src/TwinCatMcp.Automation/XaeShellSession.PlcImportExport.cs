using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>Outcome of export_plc_object.</summary>
/// <param name="Selection">The PLCopen selection XAE got ("POUs.FB_Motor;GVLs.GVL_Io", "" for the whole project).</param>
/// <param name="Manifest">What the written file holds: objects, children, languages, folders, plain-text declarations, hashes.</param>
/// <param name="Check">The file compared with the tree: missing objects and children, declarations without text.</param>
public sealed record PlcExportResult(bool Applied, bool Succeeded, string? Error, string SafetyReason, string? Detail,
    string? ExportFilePath = null, string? Selection = null, PlcOpenManifest? Manifest = null, PlcExportCheck? Check = null,
    IReadOnlyList<string>? Warnings = null, bool Blocked = false, string? BlockingDialog = null);

/// <summary>A backup taken before an import replaced an object.</summary>
public sealed record PlcImportBackup(string TreePath, string BackupPath);

/// <summary>Outcome of import_plc_object (PLCopen).</summary>
/// <param name="StagedFilePath">The copy XAE imported when targetFolder rewrote the project structure.</param>
/// <param name="Plan">Landing path, conflict and action per object; folders the import creates; refusals.</param>
/// <param name="Check">The post-check: per object state, unexpected objects, GUID changes, removed children.</param>
/// <param name="Backups">Backups of the objects a replace changed (every part from the IDE, the native file and a PLCopen export).</param>
/// <param name="Restore">Per part state of the restore after a failed replace.</param>
/// <param name="IoVariables">Variables with %I/%Q addresses in the objects the import replaces.</param>
/// <param name="XaeVersion">The TwinCAT build XAE uses, as far as it could be read.</param>
/// <param name="MayHaveApplied">XAE was called and the tree could not be read afterwards.</param>
public sealed record PlcImportResult(bool Applied, bool Succeeded, string? Error, string SafetyReason, string? Detail,
    string? ExportFilePath = null, string? StagedFilePath = null, PlcOpenManifest? Manifest = null, PlcImportPlan? Plan = null,
    PlcImportCheck? Check = null, IReadOnlyList<PlcImportBackup>? Backups = null, IReadOnlyList<PlcRestorePartResult>? Restore = null,
    IReadOnlyList<string>? IoVariables = null, string? XaeVersion = null, IReadOnlyList<string>? Warnings = null,
    bool Blocked = false, string? BlockingDialog = null, bool MayHaveApplied = false);

/// <summary>Outcome of a checked native import (import_plc_source_files).</summary>
/// <param name="Check">Per file: the created tree path, kind, GUID, children and the comparison with the file.</param>
/// <param name="ImportError">What XAE threw, when it threw. Objects may have been imported all the same (measured).</param>
/// <param name="RolledBack">Objects this call created and then deleted again (rollbackOnFailure).</param>
/// <param name="RollbackFailures">Objects the rollback could not delete.</param>
public sealed record NativeImportOutcome(bool Applied, bool Succeeded, string? Error, NativeImportCheckResult? Check, string? ImportError,
    IReadOnlyList<string>? RolledBack = null, IReadOnlyList<string>? RollbackFailures = null, bool Blocked = false, string? BlockingDialog = null);

/// <summary>
/// The import and export protocol (hardening plan section 3), built on the probe answers in docs/GRAPHICAL_PROBES.md,
/// section 7: an export goes to a temp file, is compared with the tree and only then moved into place; a PLCopen
/// import is planned against the whole tree first, replace backs up every affected object, and a post-check compares
/// the tree before and after; a native import says per file what it created.
/// </summary>
public sealed partial class XaeShellSession
{
    /// <summary>Test hook: changes the post-check of a PLCopen import before the server acts on it (gated E2E only).</summary>
    internal static Func<PlcImportCheck, PlcImportCheck>? ImportCheckHook { get; set; }

    private static readonly HashSet<string> SnapshotLeafKinds = new(StringComparer.Ordinal)
    {
        "ExternalTypes", "ExternalDataTypes", "LibraryReference", "PlaceholderReference", "TmcFile", "PlcTask", "TaskProgramCall",
    };

    // ---- tree snapshot --------------------------------------------------------------------------------------

    /// <summary>
    /// Walks the subtree at <paramref name="rootRelative"/> of a PLC project. Entries under one of
    /// <paramref name="textRoots"/> also get their GUID (from the file), language, hashes and fingerprint; their
    /// declarations go into <paramref name="declarations"/> and their implementations into
    /// <paramref name="implementations"/> when given.
    /// </summary>
    private PlcTreeSnapshot SnapshotTree(object sysManager, string projectPath, string rootRelative, IReadOnlyCollection<string>? textRoots = null,
        Dictionary<string, string>? declarations = null, int maxEntries = 5000, Dictionary<string, string>? implementations = null)
    {
        var entries = new List<PlcTreeEntry>();
        var truncated = false;
        var start = rootRelative.Length == 0 ? projectPath : $"{projectPath}^{rootRelative}";
        var item = ComInvoke(sysManager, "LookupTreeItem", start)!;
        Walk(item, rootRelative, depth: 0, withTexts: InTextRoots(rootRelative));
        return new PlcTreeSnapshot(projectPath, entries, truncated);

        bool InTextRoots(string relative) => textRoots is not null && textRoots.Any(r =>
            string.Equals(r, relative, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(r + "^", StringComparison.OrdinalIgnoreCase) || r.Length == 0);

        void Walk(object node, string relative, int depth, bool withTexts)
        {
            if (entries.Count >= maxEntries)
            {
                truncated = true;
                return;
            }
            var name = TryGetString(() => (string)ComGet(node, "Name")!) ?? "";
            var kind = DescribeItem(node);
            var path = relative.Length == 0 ? projectPath : $"{projectPath}^{relative}";
            if (withTexts && kind != "Folder")
            {
                var declaration = ReadAspect(node, implementation: false);
                var implementation = ReadAspect(node, implementation: true);
                if (declaration is not null && declarations is not null)
                    declarations[relative] = declaration;
                if (implementation is not null && implementations is not null)
                    implementations[relative] = implementation;
                var guid = TryLocate(node) is { } location ? PlcObjectFile.Find(location.FilePath, location.Names)?.Id : null;
                entries.Add(new PlcTreeEntry(path, relative, name, kind, guid,
                    implementation is null ? null : GraphicalLanguage(implementation) ?? "ST",
                    declaration is null ? null : PlcWriteProtocol.Hash(declaration),
                    implementation is null ? null : PlcWriteProtocol.Hash(implementation),
                    PlcBodyFingerprint.Of(implementation)));
            }
            else
                entries.Add(new PlcTreeEntry(path, relative, name, kind));

            if (depth >= 12 || SnapshotLeafKinds.Contains(kind))
                return;
            var count = TryGetInt(() => Convert.ToInt32(ComGet(node, "ChildCount")));
            for (var i = 1; i <= count; i++)
            {
                if (TryGetComChild(node, i) is not { } child)
                    continue;
                var childName = TryGetString(() => (string)ComGet(child, "Name")!);
                if (string.IsNullOrEmpty(childName))
                    continue;
                var childRelative = relative.Length == 0 ? childName : $"{relative}^{childName}";
                Walk(child, childRelative, depth + 1, withTexts || InTextRoots(childRelative));
            }
        }
    }

    /// <summary>The TwinCAT build XAE uses ("3.1.4024.78"), or null. See <see cref="TwinCatBuild"/>.</summary>
    internal Task<string?> TwinCatBuildAsync(CancellationToken ct) => RunAsync(() => TwinCatBuild());

    /// <summary>
    /// The build number XAE uses (4024, 4026), or null when it cannot be read. Write rules depend on it, so the
    /// fallback to the project file counts only a pinned TcVersion.
    /// </summary>
    internal async Task<int?> TwinCatBuildNumberAsync(CancellationToken ct)
    {
        try
        {
            return TwinCatBuilds.Parse(await RunAsync(() => TwinCatBuild(pinnedOnly: true)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
        {
            _logger.LogDebug(ex, "The TwinCAT build could not be read.");
            return null;
        }
    }

    /// <summary>
    /// The TwinCAT build XAE uses ("3.1.4026.27"): the remote manager's version (read only), else the TcVersion the
    /// open .tsproj records. Null when neither can be read. With <paramref name="pinnedOnly"/> the .tsproj counts only
    /// when it pins the version (TcVersionFixed="true"): an unpinned project opens with whatever build XAE uses.
    /// </summary>
    private string? TwinCatBuild(bool pinnedOnly = false)
    {
        try
        {
            if (_dte is { } dte)
            {
                var manager = RetryIfComBusy(() => (object)dte.GetObject("TcRemoteManager"));
                if (TryGetString(() => (string)ComGet(manager, "Version")!) is { Length: > 0 } version)
                    return version;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsComBusy(ex))
        {
            _logger.LogDebug(ex, "The TwinCAT remote manager's version could not be read.");
        }
        try
        {
            if (_openProjectPath is { } solution && Path.GetDirectoryName(Path.GetFullPath(solution)) is { } folder)
            {
                var projects = Directory.EnumerateFiles(folder, "*.tsproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 })
                    .Select(f => XDocument.Load(f).Root).ToList();
                if (pinnedOnly && projects.Any(r => !string.Equals((string?)r?.Attribute("TcVersionFixed"), "true", StringComparison.OrdinalIgnoreCase)))
                    return null;
                var recorded = projects.Select(r => (string?)r?.Attribute("TcVersion")).OfType<string>().Distinct().ToList();
                return recorded.Count == 1 ? recorded[0] : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            _logger.LogDebug(ex, "The TcVersion of the open project could not be read.");
        }
        return null;
    }

    private static readonly Regex IoAddressLine = new(@"^\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+AT\s+%[IQ]", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Variables with %I/%Q addresses in declarations, as "name (part)".</summary>
    private static List<string> IoVariablesOf(IReadOnlyDictionary<string, string> declarations)
        => declarations.SelectMany(d => IoAddressLine.Matches(d.Value).Select(m => $"{m.Groups["name"].Value} ({d.Key.Split('^')[^1]})")).Distinct().ToList();

    // ---- export ---------------------------------------------------------------------------------------------

    /// <summary>
    /// PLCopen export that replaces an existing file, as this overload did before the overwrite option existed. The
    /// other checks of the target still apply.
    /// </summary>
    public Task<PlcExportResult> ExportPlcObjectAsync(string treePath, string exportFilePath, string safetyReason, CancellationToken ct) =>
        ExportPlcObjectAsync(treePath, exportFilePath, overwrite: true, dryRun: false, safetyReason, ct);

    /// <summary>
    /// PLCopen export (plan section 3). Several tree paths of one PLC project may be joined with ';'. The PLC project
    /// node itself exports the whole project, only with <paramref name="exportWholeProject"/>. XAE writes to a temp file
    /// next to the target (it refuses an existing file, measured); the file's manifest is compared with the tree, and a
    /// missing object or child fails the export. Declarations without text fail it with
    /// <paramref name="requirePlainText"/>, otherwise they are named in the warnings. Only then is the file moved into place.
    /// </summary>
    public async Task<PlcExportResult> ExportPlcObjectAsync(string treePath, string exportFilePath, bool overwrite, bool dryRun, string safetyReason,
        CancellationToken ct, bool exportWholeProject = false, bool requirePlainText = false)
    {
        try
        {
            return await RunWatchingDialogsAsync(() => ExportCore(treePath, exportFilePath, overwrite, dryRun, safetyReason, exportWholeProject, requirePlainText),
                $"the export of '{treePath}'", ct, includeOwnerless: true);
        }
        catch (XaeDialogBlockedException blocked)
        {
            return new PlcExportResult(!dryRun, false, blocked.Message, safetyReason, null, Blocked: true, BlockingDialog: blocked.Title);
        }
    }

    private PlcExportResult ExportCore(string treePath, string exportFilePath, bool overwrite, bool dryRun, string safetyReason, bool exportWholeProject, bool requirePlainText)
    {
        string projectPath = "", selection, target;
        bool exists;
        var relatives = new List<string>();
        var expectations = new List<PlcExportExpectation>();
        // The bodies of the selection, read only when the LD export of this build can lose box-fed negations.
        Dictionary<string, string>? bodies = null;
        int? ruleBuild = null;
        object iecProject;
        try
        {
            var paths = (treePath ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (paths.Length == 0)
                throw new ArgumentException("treePath: give the tree path of the object to export (several joined with ';').");
            var selections = new List<string>();
            foreach (var path in paths)
            {
                var (project, relative) = SplitPlcProjectPath(path);
                if (projectPath.Length > 0 && !string.Equals(project, projectPath, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"'{path}' is in another PLC project than '{projectPath}'. Export one PLC project at a time.");
                projectPath = project;
                selections.Add(PlcOpenSelection.FromRelativePath(relative));
                relatives.Add(relative);
            }
            if (relatives.Contains(""))
            {
                if (relatives.Count > 1)
                    throw new ArgumentException("The PLC project node exports the whole project; do not combine it with other tree paths.");
                if (!exportWholeProject)
                    throw new ArgumentException($"'{paths[0]}' is the PLC project node, which exports the whole project (objects, folders and library references). " +
                                                "Pass exportWholeProject=true to do that, or give the tree path of an object or folder.");
            }
            selection = string.Join(';', selections);
            (target, exists) = PlcExportTarget.Check(exportFilePath, OpenPlcProjectDirectories(), overwrite);
            var sysManager = GetOrCreateSysManager();
            iecProject = ComInvoke(sysManager, "LookupTreeItem", projectPath)!;
            projectPath = TryGetString(() => (string)ComGet(iecProject, "PathName")!) ?? projectPath;
            ruleBuild = TwinCatBuilds.Parse(TwinCatBuild(pinnedOnly: true));
            if (!dryRun && !TwinCatBuilds.Is4026OrLater(ruleBuild))
                bodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var relative in relatives)
            {
                var snapshot = bodies is null ? SnapshotTree(sysManager, projectPath, relative) : SnapshotTree(sysManager, projectPath, relative, [relative], implementations: bodies);
                expectations.AddRange(PlcExportCheck.Expect(snapshot, relative).Where(e => expectations.All(x => !x.RelativePath.Equals(e.RelativePath, StringComparison.OrdinalIgnoreCase))));
                if (relative.Length > 0 && snapshot.Find(relative) is { } root && root.Kind != "Folder" && PlcExportCheck.ExportedKinds.Contains(root.Kind) is false)
                    throw new ArgumentException($"'{projectPath}^{relative}' is a {root.Kind}; PLCopen export takes POUs, data types, global variable lists and folders.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new PlcExportResult(false, false, $"{UnwrapComMessage(ex)} Nothing was exported.", safetyReason, null);
        }

        var what = selection.Length == 0 ? "the whole PLC project" : $"selection '{selection}'";
        var expected = $"{expectations.Count} object(s): " + string.Join(", ", expectations.Take(30).Select(e =>
            e.RelativePath + (e.Members.Count > 0 ? $" with {string.Join(", ", e.Members)}" : ""))) + (expectations.Count > 30 ? " ..." : "");
        if (dryRun)
            return new PlcExportResult(false, true, null, safetyReason,
                $"Would export {what} to '{target}'{(exists ? ", replacing the existing file (overwrite=true)" : "")}. Expected in the file: {expected}.",
                target, selection);

        var directory = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(target)}.{Guid.NewGuid():N}.tmp{Path.GetExtension(target)}");
        var warnings = new List<string>();
        try
        {
            Directory.CreateDirectory(directory);
            try
            {
                // PlcOpenExport2(file, selection, bSubTree=true) writes the object with its actions, methods and
                // properties, the same as the two-argument call (measured on 4024 and 4026).
                ComInvoke(iecProject, "PlcOpenExport2", temp, selection, true);
            }
            catch (MissingMemberException)
            {
                ComInvoke(iecProject, "PlcOpenExport", temp, selection);
                warnings.Add("XAE has no PlcOpenExport2; the two-argument export was used. It also writes the children (measured).");
            }
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                return new PlcExportResult(true, false, $"XAE reported no error, but wrote no file for {what}. Nothing was written to '{target}'.", safetyReason, null, target, selection);

            var manifest = PlcOpenManifest.Read(temp);
            var check = PlcExportCheck.Compare(manifest, expectations);
            if (!check.Complete)
                return new PlcExportResult(true, false,
                    "The export is incomplete, so it was not written to the target. " +
                    (check.MissingObjects.Count > 0 ? $"Objects not in the file: {string.Join(", ", check.MissingObjects)}. " : "") +
                    (check.MissingChildren.Count > 0 ? $"Children not in the file: {string.Join(", ", check.MissingChildren)}." : ""),
                    safetyReason, null, target, selection, manifest with { Path = target }, check);
            if (check.WithoutPlainText.Count > 0)
            {
                var text = $"Declarations not in the file as text (comments, pragmas, layout and access modifiers are lost on import): {string.Join(", ", check.WithoutPlainText)}.";
                if (requirePlainText)
                    return new PlcExportResult(true, false, text + " requirePlainText=true, so nothing was written to the target. TwinCAT 3.1.4024 writes no plain-text declarations (measured).",
                        safetyReason, null, target, selection, manifest with { Path = target }, check);
                warnings.Add(text);
            }
            if (check.NotChecked.Count > 0)
                warnings.Add($"Not checked against the file (kinds the reader does not know): {string.Join(", ", check.NotChecked)}.");
            if (bodies is not null && LdExportLossWarning(bodies, ruleBuild) is { } lost)
                warnings.Add(lost);

            File.Move(temp, target, overwrite);
            var written = PlcOpenManifest.Read(target);
            if (written.Sha256 != manifest.Sha256)
                return new PlcExportResult(true, false, $"'{target}' does not hold what XAE exported after the move; read it before using it.", safetyReason, null, target, selection, written, check);
            warnings.AddRange(written.Warnings);
            return new PlcExportResult(true, true, null, safetyReason,
                $"Exported {what} to '{target}' (PLCopen XML, {written.Bytes} bytes, SHA-256 {written.Sha256}): {written.Objects.Count} object(s), " +
                $"{written.Objects.Sum(o => o.Children.Count)} child(ren), all objects and children of the selection present.",
                target, selection, written, check, warnings.Count > 0 ? warnings.Distinct().ToList() : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new PlcExportResult(true, false, $"{UnwrapComMessage(ex)} '{target}' was not changed.", safetyReason, null, target, selection);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "The temp export file could not be removed."); }
        }
    }

    /// <summary>
    /// The warning for LD bodies whose box-fed negations the 3.1.4024 LD PLCopen export drops or moves (measured on
    /// 3.1.4024.78, docs/GRAPHICAL_PROBES.md section 14.1), or null when the bodies have none.
    /// </summary>
    internal static string? LdExportLossWarning(IReadOnlyDictionary<string, string> bodies, int? build)
    {
        if (TwinCatBuilds.Is4026OrLater(build))
            return null;
        var lost = bodies.OrderBy(b => b.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(b => LdBoxFedNegations.InNwl(b.Value).Select(n => $"{b.Key} {n}")).ToList();
        if (lost.Count == 0)
            return null;
        return $"The file is not a faithful copy: {lost.Count} negation(s) on a box input that another box feeds, in LD, are not in it as stored " +
               $"({string.Join("; ", lost.Take(10))}{(lost.Count > 10 ? " ..." : "")}). The build is {TwinCatBuilds.Describe(build)}, and the 3.1.4024 LD " +
               "PLCopen export drops such a negation or moves it to another pin (measured). The project and its compiled code keep it. Importing this " +
               "file gives a POU that builds as different logic. Move these objects with their native files (import_plc_source_files) instead.";
    }

    // ---- PLCopen import -------------------------------------------------------------------------------------

    public Task<PlcImportResult> ImportPlcObjectAsync(string plcProjectTreePath, string exportFilePath, string safetyReason, CancellationToken ct) =>
        ImportPlcObjectAsync(plcProjectTreePath, exportFilePath, dryRun: false, safetyReason, ct);

    public Task<PlcImportResult> ImportPlcObjectAsync(string plcProjectTreePath, string exportFilePath, bool dryRun, string safetyReason, CancellationToken ct) =>
        ImportPlcObjectAsync(plcProjectTreePath, exportFilePath, new PlcImportOptions(DryRun: dryRun), safetyReason, ct);

    /// <summary>
    /// PLCopen import (plan section 3). The file is read and planned against the whole PLC project tree first; a dry run
    /// stops there. With onConflict=fail any conflict refuses the import before XAE is called. Replace saves the
    /// project, backs up every object it replaces, imports, and checks; a failed check restores each replaced object by
    /// the proven route (delete, then import its native file from the backup; nothing is built or saved in between).
    /// </summary>
    public async Task<PlcImportResult> ImportPlcObjectAsync(string plcProjectTreePath, string exportFilePath, PlcImportOptions options, string safetyReason, CancellationToken ct)
    {
        try
        {
            return await RunWatchingDialogsAsync(() => ImportCore(plcProjectTreePath, exportFilePath, options, safetyReason),
                $"the import of '{exportFilePath}'", ct, includeOwnerless: true);
        }
        catch (XaeDialogBlockedException blocked)
        {
            return new PlcImportResult(!options.DryRun, false, blocked.Message, safetyReason, null, exportFilePath, Blocked: true, BlockingDialog: blocked.Title,
                MayHaveApplied: !options.DryRun);
        }
    }

    private PlcImportResult ImportCore(string plcProjectTreePath, string exportFilePath, PlcImportOptions options, string safetyReason)
    {
        PlcOpenManifest manifest;
        string projectPath;
        string? staged = null;
        var warnings = new List<string>();
        try
        {
            (projectPath, _) = SplitPlcProjectPath(plcProjectTreePath);
            manifest = PlcOpenManifest.Read(exportFilePath);
            if (!string.IsNullOrWhiteSpace(options.TargetFolder))
            {
                var stage = Path.Combine(Path.GetTempPath(), "TwinCatMcp", "plc-import", Guid.NewGuid().ToString("N"));
                staged = PlcOpenManifest.StageWithTargetFolder(manifest.Path, options.TargetFolder, stage);
                manifest = PlcOpenManifest.Read(staged);
            }
            PlcOpenConflictModes.Normalize(options.OnConflict);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new PlcImportResult(false, false, $"{ex.Message} Nothing was imported.", safetyReason, null, exportFilePath);
        }

        try
        {
            return ImportStaged(projectPath, exportFilePath, staged, manifest, options, safetyReason, warnings);
        }
        finally
        {
            if (staged is not null)
            {
                try { Directory.Delete(Path.GetDirectoryName(staged)!, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "The staged import file could not be removed."); }
            }
        }
    }

    private PlcImportResult ImportStaged(string projectPath, string exportFilePath, string? staged, PlcOpenManifest manifest, PlcImportOptions options,
        string safetyReason, List<string> warnings)
    {
        var mode = PlcOpenConflictModes.Normalize(options.OnConflict);
        object sysManager;
        PlcTreeSnapshot project;
        PlcImportPlan plan;
        string? build;
        var declarations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<string> ioVariables;
        try
        {
            sysManager = GetOrCreateSysManager();
            var iec = ComInvoke(sysManager, "LookupTreeItem", projectPath)!;
            projectPath = TryGetString(() => (string)ComGet(iec, "PathName")!) ?? projectPath;
            project = SnapshotTree(sysManager, projectPath, "");
            // Objects in the way: read their language (a replace never changes it) and their declarations (I/O addresses).
            var inTheWay = manifest.Objects.Select(o => o.LandingPath).Where(p => project.Find(p) is not null).ToList();
            if (inTheWay.Count > 0)
                project = SnapshotTree(sysManager, projectPath, "", inTheWay, declarations);
            build = TwinCatBuild();
            // The FBD/LD rules trust only the remote manager or a pinned project (an unpinned project opens with any build).
            var ruleBuild = TwinCatBuilds.Parse(TwinCatBuild(pinnedOnly: true));
            plan = PlcOpenImportPlanner.Plan(manifest, project, mode, build, options.AllowChildRemoval, ruleBuild);
            ioVariables = IoVariablesOf(declarations.Where(d => plan.Replaced.Any(r => d.Key.Equals(r.LandingPath, StringComparison.OrdinalIgnoreCase) ||
                                                                                       d.Key.StartsWith(r.LandingPath + "^", StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(d => d.Key, d => d.Value));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new PlcImportResult(false, false, $"The PLC project '{projectPath}' could not be read: {UnwrapComMessage(ex)} Nothing was imported.", safetyReason, null,
                exportFilePath, staged, manifest);
        }
        if (project.Truncated)
            warnings.Add("The PLC project has more objects than the server walks; objects past the limit were not compared.");
        warnings.AddRange(manifest.Warnings);
        warnings.AddRange(plan.Warnings);
        if (ioVariables.Count > 0)
            warnings.Add($"Variables with %I/%Q addresses in the objects the import replaces: {string.Join(", ", ioVariables.Take(20))}{(ioVariables.Count > 20 ? " ..." : "")}. " +
                         "Links are kept by symbol name (measured), but they may not survive if a variable is renamed or removed. Do not build or save between a delete and a re-import.");

        PlcImportResult Result(bool applied, bool succeeded, string? error, string? detail, PlcImportCheck? check = null, IReadOnlyList<PlcImportBackup>? backups = null,
            IReadOnlyList<PlcRestorePartResult>? restore = null, bool mayHaveApplied = false) =>
            new(applied, succeeded, error, safetyReason, detail, exportFilePath, staged, manifest, plan, check, backups, restore,
                ioVariables.Count > 0 ? ioVariables : null, build, warnings.Count > 0 ? warnings.Distinct().ToList() : null, MayHaveApplied: mayHaveApplied);

        var summary = string.Join(", ", plan.Objects.Select(o => $"{o.Kind} {o.LandingPath}: {o.Action}"));
        if (options.DryRun)
            return Result(false, !plan.Refused, plan.Refused ? string.Join(" | ", plan.Refusals) : null,
                $"Would import '{manifest.Path}' ({manifest.Bytes} bytes, SHA-256 {manifest.Sha256}) into '{projectPath}' with onConflict={mode}: {summary}.");
        if (plan.Refused)
            return Result(false, false, string.Join(" | ", plan.Refusals) + " Nothing was imported.", null);

        if (PlcLoginState() is true)
            return Result(false, false, "The PLC project is logged in (XAE is in online mode). Log out in XAE, then retry. Nothing was imported.", null);
        var lockWarnings = new List<string>();
        using var writeLock = AcquireWriteLock(lockWarnings, out var busy);
        warnings.AddRange(lockWarnings);
        if (busy is not null)
            return Result(false, false, busy.Replace("Nothing was written", "Nothing was imported", StringComparison.Ordinal), null);

        // Replace: save first, so the native files the backup copies are the state the replace overwrites.
        var backups = new List<PlcImportBackup>();
        var replaced = plan.Replaced.ToList();
        if (replaced.Count > 0)
        {
            var saved = SaveAllCore(safetyReason);
            if (!saved.Succeeded)
                return Result(false, false, $"The save before the replace failed ({saved.Error}). Nothing was imported.", null);
            warnings.Add("The project was saved before the replace, so the backup's native files hold the state the replace overwrites.");
            foreach (var item in replaced)
            {
                var treePath = $"{projectPath}^{item.LandingPath}";
                try
                {
                    var existing = ComInvoke(sysManager, "LookupTreeItem", treePath)!;
                    var location = TryLocate(existing);
                    if (location is not { Names.Count: 1 })
                        return Result(false, false, $"'{treePath}' has no native file of its own, so a failed replace could not be restored. Nothing was imported.", null);
                    var hash = ReadAspect(existing, implementation: true) is { } body ? PlcWriteProtocol.Hash(body) : null;
                    var folder = TakeBackup(existing, treePath, "import-replace", aspect: null, sha256Before: hash, location, forDelete: true);
                    ExportIntoBackup(treePath, item.ExistingKind ?? item.Kind, folder);
                    BackupStore.AddNotes(folder, [$"Taken before a PLCopen import with onConflict=replace from '{exportFilePath}'."]);
                    backups.Add(new PlcImportBackup(treePath, folder));
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
                {
                    return Result(false, false, $"The backup of '{treePath}' could not be taken ({UnwrapComMessage(ex)}). Nothing was imported.", null, backups: backups);
                }
            }
        }

        var focus = plan.Objects.Where(o => o.Action is not "create").Select(o => o.LandingPath).ToList();
        PlcTreeSnapshot before;
        try
        {
            before = SnapshotTree(sysManager, projectPath, "", focus);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return Result(false, false, $"The tree could not be read before the import: {UnwrapComMessage(ex)} Nothing was imported.", null, backups: backups);
        }

        string? importError = null;
        try
        {
            // ITcPlcIECProject::PlcOpenImport(file, options, selection "" = everything, bSubTree true = keep the
            // folders of the file). The option is the one the plan mapped from onConflict.
            _pendingSetterCalled = true;
            var iec = ComInvoke(sysManager, "LookupTreeItem", projectPath)!;
            ComInvoke(iec, "PlcOpenImport", manifest.Path, plan.Option!.Value, "", true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            importError = UnwrapComMessage(ex);
        }
        NoteTreeChange($"imported {Path.GetFileName(exportFilePath)} into {projectPath}");

        PlcImportCheck check;
        PlcTreeSnapshot after;
        try
        {
            var structure = SnapshotTree(sysManager, projectPath, "");
            var appeared = PlcTreeChanges.Compare(before, structure).Created;
            after = SnapshotTree(sysManager, projectPath, "", [.. plan.Objects.Select(o => o.LandingPath), .. appeared]);
            check = PlcImportCheck.Evaluate(plan, before, after);
            if (ImportCheckHook is { } hook)
                check = hook(check);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return Result(true, false, $"{(importError is null ? "XAE imported the file" : $"XAE threw ({importError})")}, but the tree could not be read afterwards: " +
                                       $"{UnwrapComMessage(ex)} Read the project before going on." + Backups(backups), null, backups: backups, mayHaveApplied: true);
        }
        warnings.AddRange(check.Notes);

        if (check.Succeeded && importError is null)
        {
            foreach (var r in replaced)
                _written.Forget($"{projectPath}^{r.LandingPath}");
            return Result(true, true, null,
                $"Imported '{Path.GetFileName(exportFilePath)}' into '{projectPath}': {string.Join(", ", check.Objects.Select(o => $"{o.LandingPath} {o.State}" + (o.TreePath is { } t && t != o.LandingPath ? $" as {t}" : "")))}. " +
                "Run save_project to keep it.", check, backups);
        }

        var error = (importError is null ? "" : $"XAE threw: {importError}. ") +
                    (check.Problems.Count > 0 ? $"The post-check failed: {string.Join(" | ", check.Problems)}." : "The post-check found nothing wrong.");
        if (replaced.Count == 0 || !options.RestoreOnFailure)
            return Result(check.Objects.Any(o => o.State is not "Missing") || check.UnexpectedObjects.Count > 0, false,
                error + (replaced.Count > 0 ? " Nothing was restored (restoreOnFailure=false)." : "") + Backups(backups), null, check, backups);

        // A failed replace: bring back every replaced object that changed, by the proven route.
        var restore = new List<PlcRestorePartResult>();
        foreach (var (item, backup) in replaced.Zip(backups))
        {
            if (!ChangedSubtree(before, after, item.LandingPath))
            {
                restore.Add(new PlcRestorePartResult(backup.TreePath, "object", "Restored", "unchanged by the import; nothing to restore"));
                continue;
            }
            restore.AddRange(RestoreReplaced(sysManager, backup, safetyReason));
        }
        var restored = restore.All(r => r.State == "Restored");
        var created = check.Objects.Where(o => o.Planned is "create" or "rename" && o.TreePath is not null && o.State is not "Missing").Select(o => o.TreePath!)
            .Concat(check.UnexpectedObjects).ToList();
        return Result(true, false,
            error + (restored ? " Every replaced object was restored from its backup." : " Not every replaced object could be restored; see Restore and the backups.") +
            (created.Count > 0 ? $" Objects the import created are left as they are: {string.Join(", ", created)}." : "") + Backups(backups),
            null, check, backups, restore);
    }

    private static string Backups(IReadOnlyList<PlcImportBackup> backups)
        => backups.Count == 0 ? "" : $" Backups: {string.Join(", ", backups.Select(b => b.BackupPath))}.";

    /// <summary>
    /// Whether anything in the subtree of an object changed between two snapshots (paths, texts, GUIDs). Texts are
    /// compared by their exact hash: the semantic fingerprint leaves out the CFC layout and the Ids, which are user data.
    /// </summary>
    private static bool ChangedSubtree(PlcTreeSnapshot before, PlcTreeSnapshot after, string path)
    {
        var old = before.Subtree(path);
        var now = after.Subtree(path);
        if (old.Count != now.Count)
            return true;
        foreach (var entry in old)
        {
            if (after.Find(entry.RelativePath) is not { } current)
                return true;
            if (PlcImportCheck.TextChanged(entry, current) ||
                (entry.Guid is not null && current.Guid is not null && !PlcTreeChanges.SameGuid(entry.Guid, current.Guid)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Restores an object a replace changed: deletes it (with its children) and imports its native file from the
    /// backup, the route the probes proved exact (same GUIDs, children, bodies and declarations). Nothing is built or
    /// saved in between. Returns the per-part state of the restore.
    /// </summary>
    private IReadOnlyList<PlcRestorePartResult> RestoreReplaced(object sysManager, PlcImportBackup backup, string safetyReason)
    {
        // Everything the restore needs is checked before the object is deleted: the backup loads (every part file
        // has its hash), its native file is there with its hash, and the route after the delete is the native import.
        PlcBackup loaded;
        try
        {
            loaded = BackupStore.Load(backup.BackupPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return [new PlcRestorePartResult(backup.TreePath, "object", "NotRestored", $"the backup cannot be read ({ex.Message}); the object keeps what the import left")];
        }
        if (ReplacedRestoreRefusal(loaded) is { } refusal)
            return [new PlcRestorePartResult(backup.TreePath, "object", "NotRestored", refusal + "; the object keeps what the import left")];
        try
        {
            if (TryLookupTreeItem(sysManager, backup.TreePath) is { } current)
            {
                var parent = ComGet(current, "Parent")!;
                ComInvoke(parent, "DeleteChild", (string)ComGet(current, "Name")!);
                if (TryLookupTreeItem(sysManager, backup.TreePath) is not null)
                    return [new PlcRestorePartResult(backup.TreePath, "object", "NotRestored", "the replaced object could not be deleted before the restore")];
            }
            var restored = RestoreCore(loaded, dryRun: false, safetyReason);
            return restored.Parts.Count > 0 ? restored.Parts
                : [new PlcRestorePartResult(backup.TreePath, "object", restored.Succeeded ? "Restored" : "Unknown", restored.Error)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            var exists = TryLookupTreeItem(sysManager, backup.TreePath) is not null;
            return [new PlcRestorePartResult(backup.TreePath, "object", exists ? "Unknown" : "NotRestored", $"the restore failed: {UnwrapComMessage(ex)}")];
        }
    }

    /// <summary>
    /// Why a replaced object could not be brought back from its backup once it is deleted, or null when it can: the
    /// plan for the deleted object must be the native import, and the native file must still have its hash.
    /// </summary>
    internal static string? ReplacedRestoreRefusal(PlcBackup backup)
    {
        var manifest = backup.Manifest;
        var gone = manifest.Parts.Select(p => new PlcPartState(p.TreePath, false, null, null, null)).ToList();
        var plan = PlcRestorePlanner.Plan(manifest, gone, NativeImportRestoreProven);
        if (plan.Route != "native-import")
            return $"the backup could not recreate the object after a delete ({plan.Refusal})";
        var native = manifest.NativeFile!;
        var source = Path.Combine(backup.Folder, native.File);
        if (!File.Exists(source) || !PlcWriteProtocol.HashMatches(native.Sha256, PlcBackupStore.FileHash(source)))
            return $"the backup's native file '{native.File}' is missing or was changed after the backup";
        return null;
    }

    // ---- native import --------------------------------------------------------------------------------------

    /// <summary>
    /// Native import (CreateChild 58) with a post-check (plan section 3): the parent's subtree is read before and after,
    /// and each file is matched with the object it produced, its GUID, children and texts. XAE may throw and still have
    /// imported some files (measured); the result says which. With <paramref name="rollbackOnFailure"/> a failed import
    /// deletes the objects this call created.
    /// </summary>
    public async Task<NativeImportOutcome> ImportPlcFilesCheckedAsync(string parentTreePath, IReadOnlyList<string> paths, bool rollbackOnFailure, string safetyReason,
        CancellationToken ct)
    {
        try
        {
            return await RunWatchingDialogsAsync(() => NativeImportCore(parentTreePath, paths, rollbackOnFailure), $"the native import into '{parentTreePath}'", ct,
                includeOwnerless: true);
        }
        catch (XaeDialogBlockedException blocked)
        {
            return new NativeImportOutcome(true, false, blocked.Message, null, null, Blocked: true, BlockingDialog: blocked.Title);
        }
    }

    private NativeImportOutcome NativeImportCore(string parentTreePath, IReadOnlyList<string> paths, bool rollbackOnFailure)
    {
        if (PlcLoginState() is true)
            return new NativeImportOutcome(false, false, "The PLC project is logged in (XAE is in online mode). Log out in XAE, then retry. Nothing was imported.", null, null);
        var lockWarnings = new List<string>();
        using var writeLock = AcquireWriteLock(lockWarnings, out var busy);
        if (busy is not null)
            return new NativeImportOutcome(false, false, busy.Replace("Nothing was written", "Nothing was imported", StringComparison.Ordinal), null, null);

        object sysManager, parent;
        string projectPath, parentRelative;
        PlcTreeSnapshot before;
        try
        {
            sysManager = GetOrCreateSysManager();
            (projectPath, _) = SplitPlcProjectPath(parentTreePath);
            var iec = ComInvoke(sysManager, "LookupTreeItem", projectPath)!;
            projectPath = TryGetString(() => (string)ComGet(iec, "PathName")!) ?? projectPath;
            parent = ComInvoke(sysManager, "LookupTreeItem", parentTreePath)!;
            parentRelative = PlcTreeSnapshot.Relative(projectPath, TryGetString(() => (string)ComGet(parent, "PathName")!) ?? parentTreePath);
            before = SnapshotTree(sysManager, projectPath, parentRelative);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new NativeImportOutcome(false, false, $"{UnwrapComMessage(ex)} Nothing was imported.", null, null);
        }

        string? importError = null;
        try
        {
            _pendingSetterCalled = true;
            var imported = ComInvoke(parent, "CreateChild", null, 58, null, paths.Count == 1 ? paths[0] : paths.ToArray());
            RunningXaeShells.Release(imported);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            importError = UnwrapComMessage(ex);
        }

        NativeImportCheckResult check;
        try
        {
            var structure = SnapshotTree(sysManager, projectPath, parentRelative);
            var appeared = structure.ChildrenOf(parentRelative).Where(e => before.Find(e.RelativePath) is null).Select(e => e.RelativePath).ToList();
            var after = SnapshotTree(sysManager, projectPath, parentRelative, appeared);
            check = NativeImportCheckResult.Evaluate(paths, before, after, parentRelative);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
        {
            return new NativeImportOutcome(true, false, $"The tree could not be read after the import: {UnwrapComMessage(ex)} Read the project before going on.", null, importError);
        }
        var created = check.CreatedPaths;
        if (created.Count > 0)
            NoteTreeChange($"imported {created.Count} native file(s) into {parentTreePath}");

        var succeeded = check.Succeeded && importError is null;
        var error = succeeded ? null
            : (importError is null ? "" : $"XAE threw: {importError}. ") +
              (created.Count > 0 ? $"Objects created by this call: {string.Join(", ", created)}. " : "No object was created. ") +
              string.Join(" | ", check.Files.Where(f => f.Problems.Count > 0 || f.State != "Created").Select(f => $"{Path.GetFileName(f.File)}: {f.State}" +
                  (f.Problems.Count > 0 ? $" ({string.Join("; ", f.Problems)})" : "")));
        if (succeeded || !rollbackOnFailure || created.Count == 0)
            return new NativeImportOutcome(created.Count > 0, succeeded, error, check, importError);

        var rolledBack = new List<string>();
        var failures = new List<string>();
        foreach (var relative in created.AsEnumerable().Reverse())
        {
            var treePath = $"{projectPath}^{relative}";
            try
            {
                if (TryLookupTreeItem(sysManager, treePath) is not { } item)
                    continue;
                ComInvoke(ComGet(item, "Parent")!, "DeleteChild", (string)ComGet(item, "Name")!);
                if (TryLookupTreeItem(sysManager, treePath) is null)
                    rolledBack.Add(relative);
                else
                    failures.Add($"{relative} (still there after DeleteChild)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not XaeDialogBlockedException)
            {
                failures.Add($"{relative} ({UnwrapComMessage(ex)})");
            }
        }
        return new NativeImportOutcome(failures.Count > 0, false,
            error + $" Rolled back: {(rolledBack.Count > 0 ? string.Join(", ", rolledBack) : "nothing")}." + (failures.Count > 0 ? $" Not rolled back: {string.Join(", ", failures)}." : ""),
            check, importError, rolledBack, failures.Count > 0 ? failures : null);
    }
}

/// <summary>Options of a PLCopen import.</summary>
/// <param name="OnConflict">fail (default), replace, skip or rename.</param>
/// <param name="TargetFolder">Put every object of the file under this folder (caret path relative to the PLC project); the file is staged, not changed.</param>
/// <param name="AllowChildRemoval">Accept that replace deletes children of the existing object that the file does not hold.</param>
/// <param name="RestoreOnFailure">After a failed replace, restore the replaced objects from their backups (default true).</param>
public sealed record PlcImportOptions(bool DryRun = false, string OnConflict = PlcOpenConflictModes.Fail, string? TargetFolder = null,
    bool AllowChildRemoval = false, bool RestoreOnFailure = true);
